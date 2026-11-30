using FieldNetworkAssistant.Core.Logging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Diagnostics;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

public sealed class RtspStepRow(RtspStep step, RtpReception? reception = null) : ObservableObject
{
    public RtspStep Step => step;

    public string Stage => step.Stage switch
    {
        RtspStage.Tcp => L.T("TCP connection"),
        RtspStage.Options => "OPTIONS",
        RtspStage.Describe => "DESCRIBE",
        RtspStage.Description => L.T("Stream description"),
        RtspStage.SetupTcp => L.T("Transport over TCP"),
        RtspStage.SetupUdp => L.T("Transport over UDP"),
        RtspStage.MediaTcp => L.T("Video over TCP"),
        _ => L.T("Video over UDP"),
    };

    public string Result => step.Outcome switch
    {
        RtspOutcome.Ok => L.T("OK"),
        RtspOutcome.Failed => L.T("Failed"),
        RtspOutcome.AuthenticationRequired => L.T("Sign-in required"),
        _ => L.T("Skipped"),
    };

    public bool IsGood => step.Outcome == RtspOutcome.Ok;

    public bool IsBad => step.Outcome is RtspOutcome.Failed or RtspOutcome.AuthenticationRequired;

    public string Explanation
    {
        get
        {
            var reason = step.Reason switch
            {
                RtspReason.None => string.Empty,
                RtspReason.ConnectionRefused => L.T("The device refused the connection: nothing listens on this port."),
                RtspReason.ConnectionTimedOut => L.T("No answer: the address is unreachable or a firewall drops the packets."),
                RtspReason.NetworkUnreachable => L.T("The network is unreachable from the selected interface."),
                RtspReason.ConnectionError => L.T("The connection failed."),
                RtspReason.NoAnswer => L.T("The service accepted the connection but did not answer in time."),
                RtspReason.NotRtsp => L.T("The port is open, but the answer is not valid RTSP."),
                RtspReason.StatusCode => L.F("The device answered {0}.", step.StatusCode),
                RtspReason.CredentialsNeeded => L.T("A user name and password are needed."),
                RtspReason.CredentialsRejected => L.T("The user name and password were not accepted. They were tried once."),
                RtspReason.BasicNotAllowed => L.T("The device accepts only Basic authentication, which sends the password readably. Allow it below if that is acceptable."),
                RtspReason.UnsupportedAuthentication => L.T("The device asks for an authentication method that is not supported."),
                RtspReason.Redirected => L.T("The device redirects to another address; it was not followed."),
                RtspReason.NoDescription => L.T("The answer contains no stream description."),
                RtspReason.PreviousStageFailed => L.T("An earlier step did not succeed."),
                RtspReason.NotRequested => L.T("Not requested."),
                RtspReason.ForeignControlAddress => L.T("The description points to another host; it was not contacted."),
                RtspReason.NoSession => L.T("The device opened no session, so the stream could not be requested."),
                RtspReason.NoMedia => L.T("No video packets arrived. With UDP, a firewall on this computer or on the way may drop them."),
                _ => L.T("The device does not offer this transport."),
            };
            var detail = step.Detail.Length > 0 && step.Reason != RtspReason.NotRtsp ? step.Detail : string.Empty;
            var time = step.ElapsedMs > 0 ? L.F("{0} ms", step.ElapsedMs) : string.Empty;
            var arrived = reception is { Packets: > 0 } ? ReportBuilder.Reception(reception) : string.Empty;
            return string.Join("  ", new[] { reason, arrived, detail, time }.Where(t => t.Length > 0));
        }
    }

    public void Relocalize() => OnPropertyChanged(string.Empty);
}

/// <summary>
/// Checks an RTSP service step by step. Video is requested only by the separate check, which counts packets; nothing
/// is shown or recorded.
/// </summary>
public sealed partial class RtspViewModel : PageViewModel
{
    private readonly AppServices _services;
    private readonly NetworkViewModel _network;
    private CancellationTokenSource? _stop;
    private Func<string>? _summaryText;
    private bool _composing;

    [ObservableProperty]
    private string _host = string.Empty;

    [ObservableProperty]
    private decimal? _port = RtspUrl.DefaultPort;

    [ObservableProperty]
    private string _url = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<Choice<RtspTransports>> _transportChoices = [];

    [ObservableProperty]
    private Choice<RtspTransports>? _selectedTransport;

    [ObservableProperty]
    private bool _allowBasic;

    [ObservableProperty]
    private decimal? _videoSeconds = 5;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckVideoCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(TryPathsCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private IReadOnlyList<RtspStepRow> _steps = [];

    [ObservableProperty]
    private IReadOnlyList<Field> _facts = [];

    [ObservableProperty]
    private string _sdp = string.Empty;

    [ObservableProperty]
    private string _summary = string.Empty;

    public RtspViewModel(AppServices services, IUserInterface ui, NetworkViewModel network)
    {
        _services = services;
        _network = network;
        Paths = new RtspPathsViewModel(services, ui);
        Paths.Chosen += (_, candidate) => UsePath(candidate);
        Credentials = new CredentialInput(services.Platform.Credentials);
        BuildTransports(RtspTransports.Both);
        SetSummary(() => L.T("Enter the address of a camera or recorder and press Test."));
    }

    public override string Title => L.T("RTSP tester");

    public override string Icon => "M3,6H15V18H3Z M16,10L21,7V17L16,14Z";

    public NetworkViewModel Network => _network;

    public CredentialInput Credentials { get; }

    /// <summary>Documented paths by manufacturer.</summary>
    public RtspPathsViewModel Paths { get; }

    public RtspTestResult? Result { get; private set; }

    private bool CanStart => !IsRunning;

    public override void Relocalize()
    {
        base.Relocalize();
        BuildTransports(SelectedTransport?.Value ?? RtspTransports.Both);
        Summary = _summaryText?.Invoke() ?? string.Empty;
        foreach (var step in Steps)
        {
            step.Relocalize();
        }

        ShowFacts();
        Paths.Relocalize();
    }

    /// <summary>Prepares a test of a device chosen elsewhere in the program.</summary>
    public void Prepare(Ipv4Address address, RtspFacts? known)
    {
        if (IsRunning)
        {
            return;
        }

        if (known is not null && RtspUrl.TryParse(known.Url, out var url, out _) && !known.Url.Contains("***", StringComparison.Ordinal))
        {
            Url = url.RequestUrl;
        }
        else
        {
            Host = address.ToString();
            Url = RtspUrl.Compose(Host, (int)(Port ?? RtspUrl.DefaultPort), null);
        }

        Steps = [];
        Facts = [];
        Sdp = string.Empty;
        Result = null;
        Paths.Preselect(_services.Inventory.Find(address, null));
        SetSummary(() => L.T("Enter the address of a camera or recorder and press Test."));
    }

    private void UsePath(RtspCandidate candidate)
    {
        if (!IsRunning && Host.Trim().Length > 0)
        {
            Url = RtspUrl.Compose(Host, (int)(Port ?? RtspUrl.DefaultPort), candidate.Path);
            Fail(null);
        }
        else if (Host.Trim().Length == 0)
        {
            Fail(L.T("Enter the address of the device first."));
        }
    }

    /// <summary>
    /// Asks for the description of the listed paths one after another, with the credentials typed here and no others.
    /// Stops at the first one that works, and at once when the device asks for or refuses credentials.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task TryPathsAsync()
    {
        Fail(null);
        var rows = Paths.Rows;
        if (rows.Count == 0)
        {
            Fail(L.T("Choose a manufacturer first."));
            return;
        }

        if (!RtspUrl.TryParse(RtspUrl.Compose(Host, (int)(Port ?? RtspUrl.DefaultPort), null), out var url, out var error))
        {
            Fail(error);
            return;
        }

        IsRunning = true;
        using var stop = new CancellationTokenSource();
        _stop = stop;
        try
        {
            Paths.SetStatus(() => L.T("Trying the paths..."));
            var addresses = await TracerouteRunner.ResolveTargetAsync(url.Host, stop.Token);
            if (addresses.Count == 0)
            {
                Paths.SetStatus(() => L.T("Not started."));
                Fail(L.F("'{0}' is not an IPv4 address and no address could be found for that name.", url.Host));
                return;
            }

            var (choice, problem) = Interfaces.SourceFor(_services, _network, addresses[0]);
            if (problem is not null)
            {
                Paths.SetStatus(() => L.T("Not started."));
                Fail(problem);
                return;
            }

            Credentials.Use(CredentialKey(url));
            var request = new RtspPathSearchRequest
            {
                Host = url.Host,
                Target = addresses[0],
                Port = url.Port,
                Source = choice.Source,
                Candidates = rows.Select(r => r.Candidate).ToList(),
                Credential = Credentials.Value,
                AllowBasic = AllowBasic,
            };
            var progress = new Progress<RtspAttempt>(attempt =>
            {
                var row = rows.FirstOrDefault(r => r.Candidate == attempt.Candidate);
                row?.Report(() => Outcome(attempt), attempt.Works);
            });
            var result = await Task.Run(() => _services.RtspSearch.RunAsync(request, progress, stop.Token), stop.Token);
            foreach (var attempt in result.Attempts)
            {
                rows.FirstOrDefault(r => r.Candidate == attempt.Candidate)?.Report(() => Outcome(attempt), attempt.Works);
            }

            var found = result.Attempts.FirstOrDefault(a => a.Works);
            var tried = result.Attempts.Count;
            var end = result.End;
            Paths.SetStatus(() => end switch
            {
                RtspSearchEnd.Found => L.F("A stream was described at {0}. The address is filled in above.", found!.Candidate.Path),
                RtspSearchEnd.Authentication => L.T("Stopped: the device asks for a user name and password, or did not accept them. Nothing more was sent, so that the account is not locked."),
                RtspSearchEnd.NoRtsp => L.T("Stopped: the device does not answer RTSP on this port."),
                _ => L.F("No listed path gave a stream (tried: {0}). Use ONVIF or the documentation of the device.", tried),
            });
            if (found is not null)
            {
                Url = RtspUrl.Compose(Host, url.Port, found.Candidate.Path);
                if (Credentials.Apply(CredentialKey(url), found.Result.CredentialsAccepted) is { } storing)
                {
                    Fail(storing);
                }
            }
        }
        catch (OperationCanceledException)
        {
            Paths.SetStatus(() => L.T("Test cancelled."));
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            _services.Log.Error("The RTSP path search failed", ex);
            Paths.SetStatus(() => L.T("Test failed."));
            Fail(ex.Message);
        }
        finally
        {
            _stop = null;
            IsRunning = false;
        }
    }

    private static string Outcome(RtspAttempt attempt)
    {
        var result = attempt.Result;
        var status = result.Steps.LastOrDefault(s => s.StatusCode is not null)?.StatusCode;
        return attempt.Works ? L.T("Stream described")
            : result.AuthenticationRequired && !result.CredentialsAccepted ? L.T("Sign-in required")
            : !result.EndpointDetected ? L.T("No RTSP answer")
            : status is { } code ? L.F("The device answered {0}.", code)
            : L.T("No stream description");
    }

    private void BuildTransports(RtspTransports selected)
    {
        TransportChoices =
        [
            new(RtspTransports.Both, L.T("Check TCP and UDP")),
            new(RtspTransports.Tcp, L.T("Check TCP only")),
            new(RtspTransports.Udp, L.T("Check UDP only")),
            new(RtspTransports.None, L.T("Do not check transports")),
        ];
        SelectedTransport = TransportChoices.First(c => c.Value == selected);
    }

    // The address line is what is tested; host and port are a convenient way to edit it.
    partial void OnHostChanged(string value) => Compose();

    partial void OnPortChanged(decimal? value) => Compose();

    partial void OnUrlChanged(string value)
    {
        if (!_composing && RtspUrl.TryParse(value, out var parsed, out _))
        {
            _composing = true;
            Host = parsed.Host;
            Port = parsed.Port;
            _composing = false;
            if (parsed.Embedded is { } embedded)
            {
                // A password typed into the address moves to the password field, where it is not shown.
                Credentials.UserName = embedded.UserName;
                Credentials.Password = embedded.Password;
                _composing = true;
                Url = parsed.RequestUrl;
                _composing = false;
            }
        }

        if (RtspUrl.TryParse(value, out var typed, out _) || RtspUrl.TryParse(Url, out typed, out _))
        {
            Credentials.SelectDevice(CredentialKey(typed), keepUnused: true);
        }
    }

    private void Compose()
    {
        if (_composing || Host.Trim().Length == 0)
        {
            return;
        }

        var path = RtspUrl.TryParse(Url, out var current, out _) ? current.PathAndQuery : null;
        _composing = true;
        Url = RtspUrl.Compose(Host, (int)(Port ?? RtspUrl.DefaultPort), path);
        _composing = false;
        if (RtspUrl.TryParse(Url, out var composed, out _))
        {
            Credentials.SelectDevice(CredentialKey(composed), keepUnused: true);
        }
    }

    private static string CredentialKey(RtspUrl url) => $"rtsp:{url.Host.ToLowerInvariant()}:{url.Port}";

    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task StartAsync() => RunAsync(null);

    /// <summary>Asks the device for the stream for a few seconds and counts what arrives.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private Task CheckVideoAsync() => RunAsync(TimeSpan.FromSeconds((double)Math.Clamp(VideoSeconds ?? 5, 1, 30)));

    private async Task RunAsync(TimeSpan? video)
    {
        Fail(null);
        if (!RtspUrl.TryParse(Url, out var url, out var error))
        {
            Fail(error);
            return;
        }

        IsRunning = true;
        using var stop = new CancellationTokenSource();
        _stop = stop;
        Steps = [];
        Facts = [];
        Sdp = string.Empty;
        Result = null;
        try
        {
            SetSummary(() => video is { } time ? L.F("Receiving video for {0} s per transport...", time.TotalSeconds) : L.T("Testing..."));
            var addresses = await TracerouteRunner.ResolveTargetAsync(url.Host, stop.Token);
            if (addresses.Count == 0)
            {
                SetSummary(() => L.T("Not started."));
                Fail(L.F("'{0}' is not an IPv4 address and no address could be found for that name.", url.Host));
                return;
            }

            var target = addresses[0];
            var (choice, problem) = Interfaces.SourceFor(_services, _network, target);
            if (problem is not null)
            {
                SetSummary(() => L.T("Not started."));
                Fail(problem);
                return;
            }

            Credentials.Use(CredentialKey(url));
            var credential = Credentials.Value ?? url.Embedded;
            var request = new RtspTestRequest
            {
                Url = url,
                Target = target,
                Source = choice.Source,
                Credential = credential,
                AllowBasic = AllowBasic,
                Transports = SelectedTransport?.Value ?? RtspTransports.Both,
                MediaDuration = video,
            };
            var result = await Task.Run(() => _services.Rtsp.RunAsync(request, step => OnUi(() => AddStep(step)), stop.Token), stop.Token);
            Result = result;
            Steps = result.Steps.Select(s => new RtspStepRow(s, ReceptionOf(result, s.Stage))).ToList();
            Sdp = result.Sdp ?? string.Empty;
            ShowFacts();
            SetSummary(() => Describe(result));
            Remember(result);
            if (Credentials.Apply(CredentialKey(url), result.CredentialsAccepted) is { } storing)
            {
                Fail(storing);
            }
        }
        catch (OperationCanceledException)
        {
            SetSummary(() => L.T("Test cancelled."));
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            _services.Log.Error("The RTSP test failed", ex);
            SetSummary(() => L.T("Test failed."));
            Fail(ex.Message);
        }
        finally
        {
            _stop = null;
            IsRunning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    public void Cancel() => _stop?.Cancel();

    private void AddStep(RtspStep step)
    {
        if (IsRunning && Steps.All(s => s.Step.Stage != step.Stage))
        {
            Steps = [.. Steps, new RtspStepRow(step)];
        }
    }

    private static RtpReception? ReceptionOf(RtspTestResult result, RtspStage stage) => stage switch
    {
        RtspStage.MediaTcp => result.Reception.FirstOrDefault(r => r.Transport == "TCP"),
        RtspStage.MediaUdp => result.Reception.FirstOrDefault(r => r.Transport == "UDP"),
        _ => null,
    };

    private static string Describe(RtspTestResult result) =>
        result.Reception.Any(r => r.Packets > 0) ? L.T("Video packets arrive. The picture was not decoded, shown or saved.")
        : result.StreamInfoAvailable && result.Steps.Any(s => s.Stage is RtspStage.MediaTcp or RtspStage.MediaUdp && s.Outcome != RtspOutcome.Skipped)
            ? L.T("The stream is described, but no video packets arrived.")
        : !result.TcpConnected ? L.T("No TCP connection.")
        : !result.EndpointDetected ? L.T("The port is open, but no RTSP service was detected.")
        : result.StreamInfoAvailable ? L.T("Stream information is available. Video itself was not played.")
        : result.AuthenticationRequired && !result.CredentialsAccepted ? L.T("RTSP service detected; it requires authentication.")
        : result.StreamUnavailable ? L.T("RTSP service detected; the stream is unavailable at this address.")
        : L.T("RTSP service detected; no stream information was received.");

    private void ShowFacts()
    {
        if (Result is not { } result)
        {
            return;
        }

        string YesNo(bool value) => value ? L.T("Yes") : L.T("No");
        var facts = new List<Field>
        {
            new(L.T("Tested address"), result.Url),
            new(L.T("TCP connection"), YesNo(result.TcpConnected)),
            new(L.T("RTSP service"), YesNo(result.EndpointDetected)),
            new(L.T("OPTIONS successful"), YesNo(result.OptionsSucceeded)),
            new(L.T("DESCRIBE successful"), YesNo(result.DescribeSucceeded)),
            new(L.T("Authentication required"), YesNo(result.AuthenticationRequired) + (result.AuthenticationScheme is null ? string.Empty : $" ({result.AuthenticationScheme})")),
            new(L.T("Stream information"), YesNo(result.StreamInfoAvailable)),
        };
        if (result.Server is { Length: > 0 } server)
        {
            facts.Add(new(L.T("Server"), server));
        }

        if (result.PublicMethods is { Length: > 0 } methods)
        {
            facts.Add(new(L.T("Methods"), methods));
        }

        if (result.Media.Count > 0)
        {
            facts.Add(new(L.T("Media"), string.Join(Environment.NewLine, result.Media.Select(m => m.Summary))));
        }

        if (result.Reception.Count > 0)
        {
            facts.Add(new(L.T("Received"), string.Join(Environment.NewLine, result.Reception.Select(r => $"{r.Transport}: {ReportBuilder.Reception(r)}"))));
        }

        Facts = facts;
    }

    /// <summary>Keeps the result for reports and adds it to a device that is already in the list.</summary>
    private void Remember(RtspTestResult result)
    {
        _services.RtspResults.RemoveAll(r => r.Url == result.Url);
        _services.RtspResults.Add(result);
        _services.KeepResult(Core.Sites.ResultMaps.Rtsp(result));
        if (result.EndpointDetected && _services.Inventory.Find(result.Target, null) is not null)
        {
            Store(result);
        }
    }

    private void Store(RtspTestResult result)
    {
        _services.Inventory.Enrich(result.Target, null, record => record with
        {
            Rtsp = new RtspFacts
            {
                Port = result.Port,
                Url = result.Url,
                EndpointDetected = result.EndpointDetected,
                OptionsSucceeded = result.OptionsSucceeded,
                DescribeSucceeded = result.DescribeSucceeded,
                AuthenticationRequired = result.AuthenticationRequired,
                Server = result.Server,
                Media = result.Media.Select(m => m.Summary).ToList(),

                // A later test without the video check keeps what the last check of the same stream found.
                Reception = result.Reception.Count > 0 ? result.Reception
                    : record.Rtsp is { } previous && previous.Url == result.Url ? previous.Reception : [],
                Checked = result.Checked,
            },
            OpenPorts = result.TcpConnected ? record.OpenPorts.Union([result.Port]).Order().ToList() : record.OpenPorts,
        });
        if (_services.Inventory.Save() is { } error)
        {
            Fail(error);
        }
    }

    [RelayCommand]
    private void AddToInventory()
    {
        if (Result is { } result)
        {
            Store(result);
            Info(L.T("The result is saved with the device."));
        }
        else
        {
            Info(L.T("Run a test first."));
        }
    }

    public void Clear()
    {
        _stop?.Cancel();
        _services.RtspResults.Clear();
        Steps = [];
        Facts = [];
        Sdp = string.Empty;
        Result = null;
        SetSummary(() => L.T("Enter the address of a camera or recorder and press Test."));
    }

    private void SetSummary(Func<string> text)
    {
        _summaryText = text;
        Summary = text();
    }
}

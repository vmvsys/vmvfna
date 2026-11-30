using CommunityToolkit.Mvvm.ComponentModel;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core.Capture;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>The choice of how to capture, and whether that way can be used on this computer.</summary>
public sealed partial class CaptureMethodChoice : ObservableObject
{
    private readonly AppServices _services;
    private bool _chosenByUser;
    private int _version;

    [ObservableProperty]
    private IReadOnlyList<Choice<ICaptureBackend>> _methods = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Backend))]
    [NotifyPropertyChangedFor(nameof(SupportsExpressions))]
    private Choice<ICaptureBackend>? _method;

    [ObservableProperty]
    private bool _isAvailable;

    [ObservableProperty]
    private string _detail = string.Empty;

    private bool _localizing;

    public CaptureMethodChoice(AppServices services)
    {
        _services = services;
        Localize();
    }

    public ICaptureBackend? Backend => Method?.Value;

    public bool SupportsExpressions => Backend?.SupportsExpressions == true;

    public void Localize()
    {
        var chosen = Backend;
        _localizing = true;
        Methods = [.. _services.CaptureBackends.Select(b => new Choice<ICaptureBackend>(b, b.Name))];
        Method = Methods.FirstOrDefault(m => m.Value == chosen) ?? Methods.FirstOrDefault();
        _localizing = false;
        _ = CheckAsync();
    }

    partial void OnMethodChanged(Choice<ICaptureBackend>? value)
    {
        if (!_localizing)
        {
            _chosenByUser = true;
            _ = CheckAsync();
        }
    }

    /// <summary>
    /// Asks the method whether it can be used. Until the user chooses, an installed Npcap is preferred: it shows
    /// packets as they arrive and needs no elevation.
    /// </summary>
    public async Task CheckAsync()
    {
        var version = ++_version;
        try
        {
            if (!_chosenByUser && Methods.Count > 0)
            {
                var preferred = Methods[0];
                foreach (var candidate in Methods.Where(m => m.Value.Id == NpcapBackend.BackendId))
                {
                    if ((await candidate.Value.CheckAsync()).IsAvailable)
                    {
                        preferred = candidate;
                    }
                }

                if (version != _version)
                {
                    return;
                }

                if (Method != preferred)
                {
                    _localizing = true;
                    Method = preferred;
                    _localizing = false;
                }
            }

            if (Backend is not { } backend || await backend.CheckAsync() is not { } result || version != _version)
            {
                return;
            }

            IsAvailable = result.IsAvailable;
            Detail = string.Join(Environment.NewLine, new[] { result.IsAvailable && backend.Id == NpcapBackend.BackendId ? L.F("Installed: {0}", result.Detail) : result.Detail, result.Hint }
                .Where(t => !string.IsNullOrEmpty(t)));
        }
        catch (Exception ex) when (ex is CaptureException or IOException or System.ComponentModel.Win32Exception)
        {
            _services.Log.Error("The capture method could not be checked", ex);
            (IsAvailable, Detail) = (false, ex.Message);
        }
    }
}

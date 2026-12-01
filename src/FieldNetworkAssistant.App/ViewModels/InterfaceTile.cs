using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>One network interface on the dashboard. It is updated in place, so that the tiles do not flicker.</summary>
public sealed partial class InterfaceTile(string id) : ObservableObject
{
    private (TrafficCounters Counters, long At)? _last;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _kind = string.Empty;

    [ObservableProperty]
    private string _hardware = string.Empty;

    [ObservableProperty]
    private string _state = string.Empty;

    [ObservableProperty]
    private bool _isUp;

    /// <summary>The interface the tools of the program work through.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelect))]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelect))]
    private bool _isSelectable;

    [ObservableProperty]
    private IReadOnlyList<Field> _facts = [];

    [ObservableProperty]
    private string _traffic = string.Empty;

    [ObservableProperty]
    private string _totals = string.Empty;

    /// <summary>Data moved since the previous measurement.</summary>
    [ObservableProperty]
    private bool _isBusy;

    public string Id => id;

    public bool CanSelect => IsSelectable && !IsSelected;

    /// <summary>Takes a new reading of the counters; the rate is that since the previous one.</summary>
    /// <param name="at">The time of the reading, in milliseconds of a clock that only moves forward.</param>
    public void Measure(TrafficCounters? counters, long at)
    {
        if (counters is not { } now)
        {
            _last = null;
            (Traffic, Totals, IsBusy) = (string.Empty, string.Empty, false);
            return;
        }

        Totals = L.F("Since the adapter started: received {0}, sent {1}", Amount(now.Received), Amount(now.Sent));
        if (_last is not var (before, then) || at <= then)
        {
            _last = (now, at);
            if (Traffic.Length == 0 && IsUp)
            {
                Traffic = L.T("Measuring traffic...");
            }

            return;
        }

        _last = (now, at);

        // Counters start again when an adapter is switched off and on.
        var received = Math.Max(0, now.Received - before.Received) * 8000.0 / (at - then);
        var sent = Math.Max(0, now.Sent - before.Sent) * 8000.0 / (at - then);
        IsBusy = received > 0 || sent > 0;
        Traffic = !IsUp ? string.Empty
            : IsBusy ? L.F("Now: receiving {0}, sending {1}", Rate(received), Rate(sent))
            : L.T("No traffic right now");
    }

    /// <summary>Writes the rate again, for example in another language, at the next reading.</summary>
    public void Forget()
    {
        _last = null;
        Traffic = string.Empty;
    }

    internal static string Rate(double bits) => bits switch
    {
        >= 1_000_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000_000_000:0.#} {L.T("Gbit/s")}"),
        >= 1_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000_000:0.#} {L.T("Mbit/s")}"),
        >= 1_000 => string.Create(CultureInfo.InvariantCulture, $"{bits / 1_000:0.#} {L.T("kbit/s")}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bits:0} {L.T("bit/s")}"),
    };

    internal static string Amount(long bytes) => bytes switch
    {
        >= 1L << 30 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.#} {L.T("GB")}"),
        >= 1L << 20 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 20):0.#} {L.T("MB")}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} {L.T("KB")}"),
    };
}

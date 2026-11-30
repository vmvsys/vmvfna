using System.Globalization;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.Core.Infrastructure;

public enum PoeSeverity
{
    Normal,
    Warning,
    Fault,
}

public enum PoePortState
{
    Unknown,

    /// <summary>Power is switched off by the configuration.</summary>
    Disabled,

    /// <summary>No powered device is detected.</summary>
    Searching,
    Delivering,
    Fault,
    Test,
}

/// <summary>A measured or reported power and where it comes from. No value means the device does not offer it.</summary>
public sealed record PowerValue(double? Watts, string? Source = null)
{
    public static readonly PowerValue None = new((double?)null);

    public override string ToString() => Watts is { } watts ? L.F("{0} W", watts.ToString("0.0##", CultureInfo.InvariantCulture)) : L.T("Not available");
}

public sealed record PoePortStatus
{
    public required int Group { get; init; }

    public required int Port { get; init; }

    public int? IfIndex { get; init; }

    /// <summary>The standard table numbers ports on its own; which interface that is, is inferred.</summary>
    public string PortName { get; init; } = string.Empty;

    public bool InterfaceInferred { get; init; }

    public string Mapping { get; init; } = string.Empty;

    public PoePortState State { get; init; }

    public bool? AdminEnabled { get; init; }

    /// <summary>The power class 0-4; known only while power is delivered.</summary>
    public int? Class { get; init; }

    /// <summary>The most the equipment provides to this class according to IEEE 802.3; not a measurement.</summary>
    public double? ClassLimitWatts { get; init; }

    public PowerValue Allocated { get; init; } = PowerValue.None;

    public PowerValue Consumption { get; init; } = PowerValue.None;

    public PowerValue Maximum { get; init; } = PowerValue.None;

    public PowerValue Peak { get; init; } = PowerValue.None;

    public PoeSeverity Severity { get; init; }

    public IReadOnlyList<string> Findings { get; init; } = [];

    public required PoePortReading Reading { get; init; }
}

public sealed record PoeSupplyStatus
{
    public required int Group { get; init; }

    public PowerValue Budget { get; init; } = PowerValue.None;

    public PowerValue Consumption { get; init; } = PowerValue.None;

    public PowerValue Remaining { get; init; } = PowerValue.None;

    /// <summary>Sum of the per-port allocations, when the device reports them for every delivering port.</summary>
    public PowerValue Allocated { get; init; } = PowerValue.None;

    public double? UsedPercent { get; init; }

    public int? ThresholdPercent { get; init; }

    /// <summary>1 on, 2 off, 3 faulty.</summary>
    public int? Status { get; init; }

    public PoeSeverity Severity { get; init; }

    public IReadOnlyList<string> Findings { get; init; } = [];
}

public sealed record PoeReport(IReadOnlyList<PoeSupplyStatus> Supplies, IReadOnlyList<PoePortStatus> Ports, string? Unavailable)
{
    public bool IsAvailable => Unavailable is null;
}

/// <summary>
/// Explains what a switch reports about its Power over Ethernet ports. It only reads: nothing here can switch a port.
/// </summary>
public static class PoeDiagnostics
{
    private const string Standard = "POWER-ETHERNET-MIB";
    private const string Cisco = "CISCO-POWER-ETHERNET-EXT-MIB";

    /// <summary>Power the equipment must be able to supply per class (IEEE 802.3af and 802.3at), in watts.</summary>
    public static double? ClassLimit(int powerClass) => powerClass switch
    {
        0 => 15.4,
        1 => 4.0,
        2 => 7.0,
        3 => 15.4,
        4 => 30.0,
        _ => null,
    };

    public static string StateName(PoePortState state) => state switch
    {
        PoePortState.Disabled => L.T("Disabled"),
        PoePortState.Searching => L.T("Searching"),
        PoePortState.Delivering => L.T("Delivering power"),
        PoePortState.Fault => L.T("Fault"),
        PoePortState.Test => L.T("Test mode"),
        _ => L.T("Unknown"),
    };

    public static PoeReport Analyze(SwitchSnapshot snapshot)
    {
        if (snapshot.PoePorts.Count == 0 && snapshot.PoeSupplies.Count == 0)
        {
            var section = snapshot.Section(CollectionSection.Poe);
            var reason = section.State switch
            {
                SectionState.NotCollected => L.T("Power over Ethernet data was not read."),
                SectionState.Failed => L.F("Power over Ethernet data could not be read: {0}", section.Detail),
                _ => L.T("The device returned no POWER-ETHERNET-MIB data: it may not provide PoE, not support this MIB, or not permit it for this credential."),
            };
            return new PoeReport([], [], reason);
        }

        var ports = snapshot.PoePorts.OrderBy(p => p.Group).ThenBy(p => p.Port).Select(p => Port(snapshot, p)).ToList();
        var supplies = snapshot.PoeSupplies.OrderBy(s => s.Group).Select(s => Supply(s, ports.Where(p => p.Group == s.Group).ToList())).ToList();
        return new PoeReport(supplies, ports, null);
    }

    private static PoePortStatus Port(SwitchSnapshot snapshot, PoePortReading reading)
    {
        var state = reading.AdminEnabled == false ? PoePortState.Disabled : reading.Detection switch
        {
            1 => PoePortState.Disabled,
            2 => PoePortState.Searching,
            3 => PoePortState.Delivering,
            4 or 6 => PoePortState.Fault,
            5 => PoePortState.Test,
            _ => PoePortState.Unknown,
        };
        var powerClass = state == PoePortState.Delivering && reading.Classification is >= 1 and <= 5 ? reading.Classification - 1 : null;
        var (ifIndex, mapping) = Interface(snapshot, reading);

        static PowerValue Milliwatts(long? value) => value is >= 0 ? new PowerValue(value.Value / 1000d, Cisco) : PowerValue.None;

        var findings = new List<string>();
        var severity = PoeSeverity.Normal;
        void Add(PoeSeverity level, string text)
        {
            findings.Add(text);
            severity = (PoeSeverity)Math.Max((int)severity, (int)level);
        }

        switch (state)
        {
            case PoePortState.Disabled:
                findings.Add(L.T("Power is switched off on this port."));
                break;
            case PoePortState.Searching:
                findings.Add(L.T("No powered device is detected. A connected device that stays off may not request power in a standard way, or the cable may be at fault."));
                break;
            case PoePortState.Fault:
                Add(PoeSeverity.Fault, reading.Detection == 4 ? L.T("The switch reports a power fault on this port.") : L.T("The switch reports a fault on this port."));
                break;
            case PoePortState.Test:
                Add(PoeSeverity.Warning, L.T("The port is in test mode."));
                break;
        }

        // The counters count events since the switch started; they do not say when.
        void Counter(long? value, string text)
        {
            if (value > 0)
            {
                Add(PoeSeverity.Warning, L.F(text, value));
            }
        }

        Counter(reading.PowerDeniedCount, "Power was refused {0} times since the switch started (budget or port limit).");
        Counter(reading.OverloadCount, "Overload detected {0} times since the switch started.");
        Counter(reading.ShortCount, "Short circuit detected {0} times since the switch started.");
        Counter(reading.InvalidSignatureCount, "Invalid device signature detected {0} times since the switch started.");
        if (reading.PowerAbsentCount > 0)
        {
            findings.Add(L.F("The device stopped drawing power {0} times since the switch started.", reading.PowerAbsentCount));
        }

        var consumption = Milliwatts(reading.ConsumptionMilliwatts);
        var limit = powerClass is { } c ? ClassLimit(c) : null;
        if (consumption.Watts is { } used && Milliwatts(reading.MaximumMilliwatts).Watts is { } most && most > 0 && used >= most * 0.95)
        {
            Add(PoeSeverity.Warning, L.T("The consumption is at the limit of the port."));
        }

        return new PoePortStatus
        {
            Group = reading.Group,
            Port = reading.Port,
            IfIndex = ifIndex,
            PortName = snapshot.Interface(ifIndex)?.Label ?? string.Create(CultureInfo.InvariantCulture, $"{reading.Group}.{reading.Port}"),
            InterfaceInferred = ifIndex is not null,
            Mapping = mapping,
            State = state,
            AdminEnabled = reading.AdminEnabled,
            Class = powerClass,
            ClassLimitWatts = limit,
            Allocated = Milliwatts(reading.AllocatedMilliwatts),
            Consumption = consumption,
            Maximum = Milliwatts(reading.MaximumMilliwatts),
            Peak = Milliwatts(reading.PeakMilliwatts),
            Severity = severity,
            Findings = findings,
            Reading = reading,
        };
    }

    /// <summary>
    /// POWER-ETHERNET-MIB does not say which interface a port is. A unique interface name ending in the port number
    /// is tried first, then the bridge port number. Both are assumptions and are shown as such.
    /// </summary>
    private static (int? IfIndex, string Mapping) Interface(SwitchSnapshot snapshot, PoePortReading reading)
    {
        var suffix = "/" + reading.Port.ToString(CultureInfo.InvariantCulture);
        var named = snapshot.Interfaces
            .Where(i => i.Type is null or 6 or 117 && i.Name is { } name && name.EndsWith(suffix, StringComparison.Ordinal))
            .ToList();
        var inGroup = named.Where(i => FirstNumber(i.Name!) == reading.Group).ToList();
        var match = inGroup.Count == 1 ? inGroup[0]
            : inGroup.Count == 0 && named.Count == 1 && reading.Group == 1 ? named[0]
            : null;
        if (match is not null)
        {
            return (match.Index, L.T("Inferred from the interface name"));
        }

        if (reading.Group == 1 && snapshot.IfIndexOfBridgePort(reading.Port) is { } bridged)
        {
            return (bridged, L.T("Inferred from the bridge port number"));
        }

        return (null, L.T("Interface unknown"));
    }

    private static int? FirstNumber(string name)
    {
        var digits = new string([.. name.SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(char.IsAsciiDigit)]);
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    private static PoeSupplyStatus Supply(PoeSupply supply, IReadOnlyList<PoePortStatus> ports)
    {
        var budget = supply.BudgetWatts is >= 0 ? new PowerValue(supply.BudgetWatts, Standard) : PowerValue.None;
        var consumption = supply.ConsumptionWatts is >= 0 ? new PowerValue(supply.ConsumptionWatts, Standard) : PowerValue.None;
        var delivering = ports.Where(p => p.State == PoePortState.Delivering).ToList();
        var allocated = delivering.Count > 0 && delivering.All(p => p.Allocated.Watts is not null)
            ? new PowerValue(delivering.Sum(p => p.Allocated.Watts!.Value), Cisco)
            : PowerValue.None;
        double? used = budget.Watts > 0 && consumption.Watts is { } watts ? Math.Round(watts / budget.Watts.Value * 100, 1) : null;

        var findings = new List<string>();
        var severity = PoeSeverity.Normal;
        void Add(PoeSeverity level, string text)
        {
            findings.Add(text);
            severity = (PoeSeverity)Math.Max((int)severity, (int)level);
        }

        if (supply.Status == 3)
        {
            Add(PoeSeverity.Fault, L.T("The switch reports a faulty power supply."));
        }
        else if (supply.Status == 2)
        {
            Add(PoeSeverity.Warning, L.T("The power supply for PoE is off."));
        }

        if (used is { } percent && supply.ThresholdPercent is > 0 and <= 100 && percent > supply.ThresholdPercent)
        {
            Add(PoeSeverity.Warning, L.F("Consumption is above the threshold of {0} % set on the switch.", supply.ThresholdPercent));
        }

        if (allocated.Watts is { } reserved && budget.Watts is { } total && total > 0 && reserved >= total * 0.9)
        {
            Add(PoeSeverity.Warning, L.T("Almost the whole power budget is allocated: further devices may be refused."));
        }

        return new PoeSupplyStatus
        {
            Group = supply.Group,
            Budget = budget,
            Consumption = consumption,
            Remaining = budget.Watts is { } b && consumption.Watts is { } u ? new PowerValue(Math.Max(0, b - u), Standard) : PowerValue.None,
            Allocated = allocated,
            UsedPercent = used,
            ThresholdPercent = supply.ThresholdPercent,
            Status = supply.Status,
            Severity = severity,
            Findings = findings,
        };
    }
}

using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.Core.Infrastructure;

/// <summary>
/// What to check on a switch when its tables do not arrive. Advice about a maker comes from the maker's manuals; it
/// says where settings are, not what a particular model will answer.
/// </summary>
public static class SwitchGuidance
{
    /// <summary>Whether the device names Dahua anywhere, or its own address belongs to Dahua.</summary>
    public static bool IsDahua(SwitchSnapshot? snapshot, string? vendor)
    {
        string?[] texts =
        [
            vendor, snapshot?.System.Description, snapshot?.System.Name,
            .. snapshot?.Entities.SelectMany(e => new[] { e.Manufacturer, e.Model }) ?? [],
        ];
        return texts.Any(t => t is not null && (t.Contains("Dahua", StringComparison.OrdinalIgnoreCase) || t.Contains("DH-PFS", StringComparison.OrdinalIgnoreCase)));
    }

    /// <param name="vendor">The maker of the switch's MAC address, when known.</param>
    /// <param name="answered">False when the last attempt to read the switch got no tables at all.</param>
    public static IReadOnlyList<string> For(SwitchSnapshot? snapshot, string? vendor, bool answered)
    {
        var hints = new List<string>();
        if (!answered)
        {
            hints.Add(L.T("Check that SNMP is enabled on the switch, that the profile matches its version and credentials, and that the address of this computer is allowed to ask."));
        }

        if (snapshot?.Sections.Any(s => s.State == SectionState.Empty) == true)
        {
            hints.Add(L.T("Some tables are empty. If the switch has them, check the SNMP view of the community or user: it must include 1.3.6.1 (standard tables), 1.0.8802 (LLDP) and 1.2.840 (link aggregation)."));
        }

        if (IsDahua(snapshot, vendor))
        {
            hints.Add(L.T("Dahua switches: in the web interface SNMP is under Advanced > Configuration > Security > SNMP (System, Communities, Users, Groups, Views); on some models under Device > SNMP Settings."));
            hints.Add(L.T("Dahua switches: some manuals state 3DES as the only SNMPv3 encryption; choose the same in the profile as on the switch. Prefer SHA authentication with it."));
            hints.Add(L.T("Dahua's manuals do not list which tables the switches provide over SNMP: what appears here depends on the model and firmware."));
        }

        return hints;
    }
}

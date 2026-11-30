using FieldNetworkAssistant.Core.Inventory;

namespace FieldNetworkAssistant.Core.Infrastructure;

/// <summary>Writes the switch port of every known device into the device list, where the tables give one answer.</summary>
public static class PortAssignments
{
    /// <summary>
    /// A device for which nothing can be concluded keeps what was recorded before, with its time: old data is not
    /// removed silently. Returns how many records received a port.
    /// </summary>
    public static int Apply(DeviceInventory inventory, IReadOnlyList<SwitchSnapshot> switches)
    {
        if (switches.Count == 0)
        {
            return 0;
        }

        var lookup = PortMapper.Index(switches);
        return inventory.EnrichExisting(record =>
        {
            if (record.Mac is not { } mac || lookup.Find(mac, record.IpAddress).Best is not { } port)
            {
                return null;
            }

            return record with
            {
                SwitchPort = new SwitchPortFacts
                {
                    SwitchName = port.Switch.DisplayName,
                    SwitchAddress = port.Switch.Address,
                    Port = port.PortName,
                    Vlans = port.Vlans,
                    Confidence = port.Confidence,
                    Checked = port.Switch.CollectedAt,
                },
            };
        });
    }
}

using System.Globalization;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Infrastructure;

/// <summary>Neighbours, hardware and power: LLDP-MIB, CISCO-CDP-MIB, ENTITY-MIB and POWER-ETHERNET-MIB.</summary>
public sealed partial class SwitchCollector
{
    private const string LldpLocal = "1.0.8802.1.1.2.1.3.";
    private const string LldpRemote = "1.0.8802.1.1.2.1.4.1.1.";
    private const string LldpRemoteAddress = "1.0.8802.1.1.2.1.4.2.1.3";
    private const string LldpRemoteVlan = "1.0.8802.1.1.2.1.5.32962.1.3.1.1.1";
    private const string CdpEntry = "1.3.6.1.4.1.9.9.23.1.2.1.1.";
    private const string EntityEntry = "1.3.6.1.2.1.47.1.1.1.1.";
    private const string PoePortEntry = "1.3.6.1.2.1.105.1.1.1.";
    private const string PoeMainEntry = "1.3.6.1.2.1.105.1.3.1.1.";
    private const string CiscoPoeEntry = "1.3.6.1.4.1.9.9.402.1.2.1.";

    private static async Task<(string? Chassis, IReadOnlyList<LldpNeighbor>)> ReadLldpAsync(TableReader reader, SwitchSnapshot snapshot, CancellationToken ct)
    {
        var own = await reader.GetAsync([LldpLocal + "1.0", LldpLocal + "2.0"], ct).ConfigureAwait(false);
        var ownSubtype = own.FirstOrDefault(b => b.Oid == LldpLocal + "1.0")?.Number;
        var chassis = own.FirstOrDefault(b => b.Oid == LldpLocal + "2.0") is { } id ? ChassisText((int?)ownSubtype, id) : null;

        // Rows of the remote tables are keyed by time mark, local port number and neighbour number.
        async Task<Dictionary<(uint, uint, uint), SnmpVarBind>> Remote(string oid)
        {
            var rows = new Dictionary<(uint, uint, uint), SnmpVarBind>();
            foreach (var (index, value) in await reader.ColumnAsync(oid, ct).ConfigureAwait(false))
            {
                if (index.Length == 3)
                {
                    rows[(index[0], index[1], index[2])] = value;
                }
            }

            return rows;
        }

        var chassisTypes = await Remote(LldpRemote + "4").ConfigureAwait(false);
        var chassisIds = await Remote(LldpRemote + "5").ConfigureAwait(false);
        var portTypes = await Remote(LldpRemote + "6").ConfigureAwait(false);
        var portIds = await Remote(LldpRemote + "7").ConfigureAwait(false);
        var portDescriptions = await Remote(LldpRemote + "8").ConfigureAwait(false);
        var names = await Remote(LldpRemote + "9").ConfigureAwait(false);
        var descriptions = await Remote(LldpRemote + "10").ConfigureAwait(false);
        var capabilities = await Remote(LldpRemote + "12").ConfigureAwait(false);
        var rows = chassisIds.Keys.Union(portIds.Keys).Union(names.Keys).OrderBy(k => k.Item2).ThenBy(k => k.Item3).ToList();
        if (rows.Count == 0)
        {
            return (chassis, []);
        }

        var vlans = await Remote(LldpRemoteVlan).ConfigureAwait(false);

        // The management address is part of the index: ..., subtype, length, address bytes.
        var addresses = new Dictionary<(uint, uint, uint), List<string>>();
        foreach (var (index, _) in await reader.ColumnAsync(LldpRemoteAddress, ct).ConfigureAwait(false))
        {
            if (index.Length >= 6 && index[4] == index.Length - 5 && AddressText(index[3], index.AsSpan(5)) is { } address)
            {
                var key = (index[0], index[1], index[2]);
                (addresses.TryGetValue(key, out var list) ? list : addresses[key] = []).Add(address);
            }
        }

        var localTypes = await reader.ByNumberAsync(LldpLocal + "7.1.2", ct).ConfigureAwait(false);
        var localIds = await reader.ByNumberAsync(LldpLocal + "7.1.3", ct).ConfigureAwait(false);
        var localDescriptions = await reader.ByNumberAsync(LldpLocal + "7.1.4", ct).ConfigureAwait(false);

        var neighbors = new List<LldpNeighbor>();
        foreach (var key in rows)
        {
            var port = (int)Math.Min(key.Item2, int.MaxValue);
            var localType = (int?)Number(localTypes, port);
            var localId = localIds.TryGetValue(port, out var local) ? PortText(localType, local) : null;
            var (ifIndex, source) = LocalInterface(snapshot, port, localType, localId, Text(localDescriptions, port));
            var chassisType = (int?)chassisTypes.GetValueOrDefault(key)?.Number;
            var portType = (int?)portTypes.GetValueOrDefault(key)?.Number;
            neighbors.Add(new LldpNeighbor
            {
                LocalPort = port,
                LocalIfIndex = ifIndex,
                LocalSource = source,
                LocalPortId = localId ?? Text(localDescriptions, port),
                ChassisIdSubtype = chassisType,
                ChassisId = chassisIds.GetValueOrDefault(key) is { } c ? ChassisText(chassisType, c) : null,
                PortIdSubtype = portType,
                PortId = portIds.GetValueOrDefault(key) is { } p ? PortText(portType, p) : null,
                PortDescription = portDescriptions.GetValueOrDefault(key)?.Text,
                SystemName = names.GetValueOrDefault(key)?.Text,
                SystemDescription = descriptions.GetValueOrDefault(key)?.Text,
                Capabilities = capabilities.GetValueOrDefault(key) is { } bits ? LldpCapabilities(bits.Content) : [],
                ManagementAddresses = addresses.TryGetValue(key, out var found) ? found : [],
                PortVlan = vlans.GetValueOrDefault(key)?.Number is >= 1 and <= 4094 and var vlan ? (int)vlan : null,
            });
        }

        return (chassis, neighbors);
    }

    /// <summary>
    /// The interface behind an LLDP port number. First the port's own identifier or description is compared with the
    /// interface names; only then is the number itself assumed to be the bridge port, which is common but not required.
    /// </summary>
    internal static (int? IfIndex, LocalPortSource Source) LocalInterface(SwitchSnapshot snapshot, int port, int? idSubtype, string? id, string? description)
    {
        foreach (var text in new[] { id, description })
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            // Subtype 3: the identifier is the MAC address of the port.
            if (idSubtype == 3 && MacAddress.TryParse(text, out var mac))
            {
                var owners = snapshot.Interfaces.Where(i => i.Mac == mac).ToList();
                if (owners.Count == 1)
                {
                    return (owners[0].Index, LocalPortSource.Matched);
                }

                continue;
            }

            foreach (var field in new Func<SwitchInterface, string?>[] { i => i.Name, i => i.Description, i => i.Alias })
            {
                var matches = snapshot.Interfaces.Where(i => string.Equals(field(i), text, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 1)
                {
                    return (matches[0].Index, LocalPortSource.Matched);
                }
            }
        }

        if (snapshot.IfIndexOfBridgePort(port) is { } bridged)
        {
            return (bridged, LocalPortSource.Inferred);
        }

        return snapshot.Interface(port) is not null ? (port, LocalPortSource.Inferred) : (null, LocalPortSource.Unknown);
    }

    private static async Task<IReadOnlyList<CdpNeighbor>> ReadCdpAsync(TableReader reader, CancellationToken ct)
    {
        // Indexed by the local interface and a neighbour number.
        async Task<Dictionary<(uint, uint), SnmpVarBind>> Column(int number)
        {
            var rows = new Dictionary<(uint, uint), SnmpVarBind>();
            foreach (var (index, value) in await reader.ColumnAsync(CdpEntry + number.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false))
            {
                if (index.Length == 2)
                {
                    rows[(index[0], index[1])] = value;
                }
            }

            return rows;
        }

        var devices = await Column(6).ConfigureAwait(false);
        var ports = await Column(7).ConfigureAwait(false);
        var rows = devices.Keys.Union(ports.Keys).Order().ToList();
        if (rows.Count == 0)
        {
            return [];
        }

        var addressTypes = await Column(3).ConfigureAwait(false);
        var addresses = await Column(4).ConfigureAwait(false);
        var versions = await Column(5).ConfigureAwait(false);
        var platforms = await Column(8).ConfigureAwait(false);
        var capabilities = await Column(9).ConfigureAwait(false);
        var vlans = await Column(11).ConfigureAwait(false);

        return [.. rows.Select(key => new CdpNeighbor
        {
            LocalIfIndex = (int)Math.Min(key.Item1, int.MaxValue),
            DeviceId = devices.GetValueOrDefault(key)?.Text,
            PortId = ports.GetValueOrDefault(key)?.Text,
            Platform = platforms.GetValueOrDefault(key)?.Text,
            SoftwareVersion = versions.GetValueOrDefault(key)?.Text,

            // Address type 1 is IP.
            Address = addressTypes.GetValueOrDefault(key)?.Number == 1 && addresses.GetValueOrDefault(key)?.Content is { Length: 4 } ip ? string.Join('.', ip) : null,
            Capabilities = capabilities.GetValueOrDefault(key) is { } bits ? CdpCapabilities(bits.Content) : [],
            NativeVlan = vlans.GetValueOrDefault(key)?.Number is >= 1 and <= 4094 and var vlan ? (int)vlan : null,
        })];
    }

    private static async Task<IReadOnlyList<EntityItem>> ReadEntitiesAsync(TableReader reader, CancellationToken ct)
    {
        Task<Dictionary<int, SnmpVarBind>> Column(int number) => reader.ByNumberAsync(EntityEntry + number.ToString(CultureInfo.InvariantCulture), ct);

        var classes = await Column(5).ConfigureAwait(false);
        if (classes.Count == 0)
        {
            return [];
        }

        var descriptions = await Column(2).ConfigureAwait(false);
        var names = await Column(7).ConfigureAwait(false);
        var software = await Column(10).ConfigureAwait(false);
        var serials = await Column(11).ConfigureAwait(false);
        var manufacturers = await Column(12).ConfigureAwait(false);
        var models = await Column(13).ConfigureAwait(false);

        // Chassis, stacks, modules and power supplies, and anything else with a serial number.
        return [.. classes.Keys.Order()
            .Where(i => classes[i].Number is 3 or 6 or 9 or 11 || Text(serials, i) is not null)
            .Select(i => new EntityItem
            {
                Index = i,
                Class = (int?)classes[i].Number,
                Name = Text(names, i),
                Description = Text(descriptions, i),
                Manufacturer = Text(manufacturers, i),
                Model = Text(models, i),
                Serial = Text(serials, i),
                SoftwareRevision = Text(software, i),
            })];
    }

    private static async Task<(IReadOnlyList<PoePortReading>, IReadOnlyList<PoeSupply>)> ReadPoeAsync(TableReader reader, CancellationToken ct)
    {
        // Port tables are indexed by the group and the port in it.
        async Task<Dictionary<(uint, uint), SnmpVarBind>> Port(string oid)
        {
            var rows = new Dictionary<(uint, uint), SnmpVarBind>();
            foreach (var (index, value) in await reader.ColumnAsync(oid, ct).ConfigureAwait(false))
            {
                if (index.Length == 2)
                {
                    rows[(index[0], index[1])] = value;
                }
            }

            return rows;
        }

        Task<Dictionary<(uint, uint), SnmpVarBind>> Standard(int number) => Port(PoePortEntry + number.ToString(CultureInfo.InvariantCulture));

        var supplies = new List<PoeSupply>();
        var power = await reader.ByNumberAsync(PoeMainEntry + "2", ct).ConfigureAwait(false);
        if (power.Count > 0)
        {
            var status = await reader.ByNumberAsync(PoeMainEntry + "3", ct).ConfigureAwait(false);
            var consumption = await reader.ByNumberAsync(PoeMainEntry + "4", ct).ConfigureAwait(false);
            var threshold = await reader.ByNumberAsync(PoeMainEntry + "5", ct).ConfigureAwait(false);
            supplies.AddRange(power.Keys.Order().Select(g => new PoeSupply
            {
                Group = g,
                BudgetWatts = Number(power, g),
                Status = (int?)Number(status, g),
                ConsumptionWatts = Number(consumption, g),
                ThresholdPercent = (int?)Number(threshold, g),
            }));
        }

        var detection = await Standard(6).ConfigureAwait(false);
        if (detection.Count == 0)
        {
            return ([], supplies);
        }

        var admin = await Standard(3).ConfigureAwait(false);
        var priority = await Standard(7).ConfigureAwait(false);
        var absent = await Standard(8).ConfigureAwait(false);
        var types = await Standard(9).ConfigureAwait(false);
        var classes = await Standard(10).ConfigureAwait(false);
        var invalid = await Standard(11).ConfigureAwait(false);
        var denied = await Standard(12).ConfigureAwait(false);
        var overload = await Standard(13).ConfigureAwait(false);
        var shorted = await Standard(14).ConfigureAwait(false);

        // The Cisco extension adds measured and allocated power per port.
        var maximum = await Port(CiscoPoeEntry + "6").ConfigureAwait(false);
        var allocated = await Port(CiscoPoeEntry + "7").ConfigureAwait(false);
        var available = await Port(CiscoPoeEntry + "8").ConfigureAwait(false);
        var used = await Port(CiscoPoeEntry + "9").ConfigureAwait(false);
        var peak = await Port(CiscoPoeEntry + "10").ConfigureAwait(false);

        var ports = detection.Keys.Order().Select(key =>
        {
            long? Value(Dictionary<(uint, uint), SnmpVarBind> column) => column.GetValueOrDefault(key)?.Number;
            return new PoePortReading
            {
                Group = (int)Math.Min(key.Item1, int.MaxValue),
                Port = (int)Math.Min(key.Item2, int.MaxValue),
                AdminEnabled = Value(admin) is { } a ? a == 1 : null,
                Detection = (int?)Value(detection),
                Priority = (int?)Value(priority),
                Classification = (int?)Value(classes),
                TypeText = types.GetValueOrDefault(key)?.Text,
                PowerAbsentCount = Value(absent),
                InvalidSignatureCount = Value(invalid),
                PowerDeniedCount = Value(denied),
                OverloadCount = Value(overload),
                ShortCount = Value(shorted),
                MaximumMilliwatts = Value(maximum),
                AllocatedMilliwatts = Value(allocated),
                AvailableMilliwatts = Value(available),
                ConsumptionMilliwatts = Value(used),
                PeakMilliwatts = Value(peak),
            };
        }).ToList();
        return (ports, supplies);
    }

    private static string? ChassisText(int? subtype, SnmpVarBind value) => subtype switch
    {
        4 => Mac(value.Content)?.ToString(),
        5 => NetworkAddressText(value.Content),
        _ => IdentifierText(value),
    };

    private static string? PortText(int? subtype, SnmpVarBind value) => subtype switch
    {
        3 => Mac(value.Content)?.ToString(),
        4 => NetworkAddressText(value.Content),
        _ => IdentifierText(value),
    };

    /// <summary>An identifier as text; binary ones in hexadecimal.</summary>
    private static string? IdentifierText(SnmpVarBind value) =>
        value.Content.Length == 0 ? null : SnmpMib.IsPrintable(value.Content) ? value.Text : SnmpMib.Hex(value.Content);

    /// <summary>An IANA address family number followed by the address.</summary>
    private static string? NetworkAddressText(byte[] content) =>
        content.Length < 2 ? null
        : content[0] == 1 && content.Length == 5 ? string.Join('.', content[1..])
        : content[0] == 2 && content.Length == 17 ? new System.Net.IPAddress(content.AsSpan(1)).ToString()
        : SnmpMib.Hex(content);

    /// <summary>A management address from index numbers: family 1 is IPv4, 2 is IPv6.</summary>
    private static string? AddressText(uint family, ReadOnlySpan<uint> parts)
    {
        var bytes = new byte[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] > 255)
            {
                return null;
            }

            bytes[i] = (byte)parts[i];
        }

        return family switch
        {
            1 when bytes.Length == 4 => string.Join('.', bytes),
            2 when bytes.Length == 16 => new System.Net.IPAddress(bytes).ToString(),
            _ => null,
        };
    }

    /// <summary>A BITS value: bit 0 is the highest bit of the first byte.</summary>
    internal static IReadOnlyList<string> LldpCapabilities(byte[] content)
    {
        string[] names = ["other", "repeater", "bridge", "wlan-access-point", "router", "telephone", "docsis", "station"];
        return content.Length == 0 ? [] : [.. names.Where((_, bit) => (content[0] & (0x80 >> bit)) != 0)];
    }

    /// <summary>A big-endian bit field.</summary>
    internal static IReadOnlyList<string> CdpCapabilities(byte[] content)
    {
        string[] names = ["router", "transparent-bridge", "source-route-bridge", "switch", "host", "igmp", "repeater", "telephone"];
        if (content.Length is 0 or > 4)
        {
            return [];
        }

        uint value = 0;
        foreach (var b in content)
        {
            value = (value << 8) | b;
        }

        return [.. names.Where((_, bit) => (value & (1u << bit)) != 0)];
    }
}

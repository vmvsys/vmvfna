using System.Globalization;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>Values of a simulated device. The numbers are invented; no real equipment is described.</summary>
public sealed class MibTree(Dictionary<string, (byte Tag, byte[] Content)> values)
{
    public MibTree Number(string oid, long value, byte tag = BerTag.Integer)
    {
        var encoded = Ber.Integer(value, tag);
        values[oid] = (tag, encoded[2..]);
        return this;
    }

    public MibTree Text(string oid, string value)
    {
        values[oid] = (BerTag.OctetString, Encoding.UTF8.GetBytes(value));
        return this;
    }

    public MibTree Bytes(string oid, params byte[] value)
    {
        values[oid] = (BerTag.OctetString, value);
        return this;
    }

    public MibTree Mac(string oid, string mac) => Bytes(oid, MacBytes(mac));

    public static byte[] MacBytes(string mac)
    {
        var value = MacAddress.Parse(mac).Value;
        return [.. Enumerable.Range(0, 6).Select(i => (byte)(value >> (40 - (8 * i))))];
    }

    /// <summary>A MAC address as the six numbers of a table index.</summary>
    public static string Index(string mac) => string.Join('.', MacBytes(mac));

    public MibTree Interface(int index, string name, bool up = true, int type = 6, string? alias = null, long megabits = 1000)
    {
        Text($"1.3.6.1.2.1.2.2.1.2.{index}", name.Replace("Gi", "GigabitEthernet", StringComparison.Ordinal));
        Number($"1.3.6.1.2.1.2.2.1.3.{index}", type);
        Number($"1.3.6.1.2.1.2.2.1.4.{index}", 1500);
        Number($"1.3.6.1.2.1.2.2.1.5.{index}", Math.Min(megabits * 1_000_000, uint.MaxValue), BerTag.Gauge32);
        Mac($"1.3.6.1.2.1.2.2.1.6.{index}", string.Create(CultureInfo.InvariantCulture, $"02:AA:00:00:{index / 256:X2}:{index % 256:X2}"));
        Number($"1.3.6.1.2.1.2.2.1.7.{index}", 1);
        Number($"1.3.6.1.2.1.2.2.1.8.{index}", up ? 1 : 2);
        Number($"1.3.6.1.2.1.2.2.1.14.{index}", index, BerTag.Counter32);
        Text($"1.3.6.1.2.1.31.1.1.1.1.{index}", name);
        Number($"1.3.6.1.2.1.31.1.1.1.6.{index}", 5_000_000_000 + index, BerTag.Counter64);
        Number($"1.3.6.1.2.1.31.1.1.1.10.{index}", 7_000_000_000 + index, BerTag.Counter64);
        Number($"1.3.6.1.2.1.31.1.1.1.15.{index}", megabits, BerTag.Gauge32);
        if (alias is not null)
        {
            Text($"1.3.6.1.2.1.31.1.1.1.18.{index}", alias);
        }

        return this;
    }

    public MibTree BridgePort(int port, int ifIndex) => Number($"1.3.6.1.2.1.17.1.4.1.2.{port}", ifIndex);

    public MibTree Learned(string mac, int port, int status = 3) =>
        Number($"1.3.6.1.2.1.17.4.3.1.2.{Index(mac)}", port).Number($"1.3.6.1.2.1.17.4.3.1.3.{Index(mac)}", status);

    public MibTree VlanLearned(int database, string mac, int port, int status = 3) =>
        Number($"1.3.6.1.2.1.17.7.1.2.2.1.2.{database}.{Index(mac)}", port).Number($"1.3.6.1.2.1.17.7.1.2.2.1.3.{database}.{Index(mac)}", status);

    public MibTree Vlan(int vlan, int database, string name) =>
        Number($"1.3.6.1.2.1.17.7.1.4.2.1.3.0.{vlan}", database, BerTag.Gauge32).Text($"1.3.6.1.2.1.17.7.1.4.3.1.1.{vlan}", name);

    public MibTree LldpLocalPort(int number, string interfaceName) =>
        Number($"1.0.8802.1.1.2.1.3.7.1.2.{number}", 5).Text($"1.0.8802.1.1.2.1.3.7.1.3.{number}", interfaceName);

    public MibTree LldpNeighbor(int localPort, string chassisMac, string portName, string systemName, byte capabilities, string? address = null, int remote = 1)
    {
        var index = $"0.{localPort}.{remote}";
        const string entry = "1.0.8802.1.1.2.1.4.1.1.";
        Number($"{entry}4.{index}", 4);
        Mac($"{entry}5.{index}", chassisMac);
        Number($"{entry}6.{index}", 5);
        Text($"{entry}7.{index}", portName);
        Text($"{entry}8.{index}", portName + " description");
        Text($"{entry}9.{index}", systemName);
        Text($"{entry}10.{index}", systemName + " software");
        Bytes($"{entry}12.{index}", capabilities, 0);
        if (address is not null)
        {
            Number($"1.0.8802.1.1.2.1.4.2.1.3.{index}.1.4.{address}", 2);
        }

        return this;
    }

    public MibTree CdpNeighbor(int ifIndex, string deviceId, string port, string address, uint capabilities, string platform = "cisco C9300", int vlan = 1)
    {
        var index = $"{ifIndex}.1";
        const string entry = "1.3.6.1.4.1.9.9.23.1.2.1.1.";
        Number($"{entry}3.{index}", 1);
        Bytes($"{entry}4.{index}", [.. address.Split('.').Select(p => byte.Parse(p, CultureInfo.InvariantCulture))]);
        Text($"{entry}5.{index}", "IOS XE 17.9");
        Text($"{entry}6.{index}", deviceId);
        Text($"{entry}7.{index}", port);
        Text($"{entry}8.{index}", platform);
        Bytes($"{entry}9.{index}", (byte)(capabilities >> 24), (byte)(capabilities >> 16), (byte)(capabilities >> 8), (byte)capabilities);
        return Number($"{entry}11.{index}", vlan);
    }

    public MibTree PoePort(int port, int detection, int? classification = null, int group = 1, bool enabled = true)
    {
        const string entry = "1.3.6.1.2.1.105.1.1.1.";
        Number($"{entry}3.{group}.{port}", enabled ? 1 : 2);
        Number($"{entry}6.{group}.{port}", detection);
        Number($"{entry}7.{group}.{port}", 3);
        if (classification is { } c)
        {
            Number($"{entry}10.{group}.{port}", c);
        }

        return Number($"{entry}12.{group}.{port}", 0, BerTag.Counter32).Number($"{entry}13.{group}.{port}", 0, BerTag.Counter32);
    }

    public MibTree PoeSupply(long budget, long consumption, int threshold = 80, int status = 1, int group = 1) =>
        Number($"1.3.6.1.2.1.105.1.3.1.1.2.{group}", budget, BerTag.Gauge32)
            .Number($"1.3.6.1.2.1.105.1.3.1.1.3.{group}", status)
            .Number($"1.3.6.1.2.1.105.1.3.1.1.4.{group}", consumption, BerTag.Gauge32)
            .Number($"1.3.6.1.2.1.105.1.3.1.1.5.{group}", threshold);
}

/// <summary>
/// A small network: an access switch with cameras, a telephone with a computer behind it, an uplink to a core switch
/// and an aggregated link to a second access switch.
/// </summary>
public static class LabNetwork
{
    public const string AccessMac = "02:AA:00:00:00:00";
    public const string CoreMac = "02:CC:00:00:00:00";
    public const string Camera1 = "00:11:22:33:44:01";
    public const string Camera2 = "00:11:22:33:44:02";
    public const string Phone = "00:55:66:00:00:01";
    public const string Computer = "00:55:66:00:00:02";
    public const string BehindLag = "00:77:88:00:00:01";
    public const string CoreAddress = "10.0.0.1";

    public static FakeSnmpAgent AccessSwitch()
    {
        var agent = new FakeSnmpAgent();
        var mib = new MibTree(agent.Values);
        mib.Text("1.3.6.1.2.1.1.5.0", "sw-access");
        mib.Mac("1.3.6.1.2.1.17.1.1.0", AccessMac);
        foreach (var port in new[] { 1, 2, 3, 24, 25, 26 })
        {
            mib.Interface(port, $"Gi1/0/{port}", port != 3, alias: port == 1 ? "Entrance camera" : null);
        }

        mib.Interface(100, "Po1", type: 161, megabits: 20_000);
        mib.Number("1.2.840.10006.300.43.1.2.1.1.13.25", 100).Number("1.2.840.10006.300.43.1.2.1.1.13.26", 100);
        mib.BridgePort(1, 1).BridgePort(2, 2).BridgePort(3, 3).BridgePort(4, 24).BridgePort(5, 100);

        // Filtering database numbers differ from VLAN numbers on purpose.
        mib.Vlan(10, 1, "Cameras").Vlan(20, 2, "Office");
        mib.Number("1.3.6.1.2.1.17.7.1.4.5.1.1.1", 10, BerTag.Gauge32);
        mib.VlanLearned(1, Camera1, 1);
        mib.VlanLearned(2, Phone, 2).VlanLearned(2, Computer, 2);
        mib.VlanLearned(1, Camera2, 4).VlanLearned(1, CoreMac, 4);
        mib.VlanLearned(2, BehindLag, 5);
        mib.VlanLearned(1, "02:AA:00:00:00:01", 0, status: 4);
        mib.Learned(Camera1, 1);

        // The LLDP port numbers deliberately differ from the bridge port numbers.
        mib.Text("1.0.8802.1.1.2.1.3.3.0", "sw-access").Number("1.0.8802.1.1.2.1.3.1.0", 4).Mac("1.0.8802.1.1.2.1.3.2.0", AccessMac);
        mib.LldpLocalPort(524, "Gi1/0/24").LldpLocalPort(502, "Gi1/0/2");
        mib.LldpNeighbor(524, CoreMac, "Te1/0/1", "sw-core", 0x28, CoreAddress);
        mib.LldpNeighbor(502, "00:55:66:00:00:01", "port 1", "phone-reception", 0x04);
        mib.CdpNeighbor(24, "sw-core.example", "TenGigabitEthernet1/0/1", CoreAddress, 0x09);

        mib.Number("1.3.6.1.2.1.47.1.1.1.1.5.1", 3).Text("1.3.6.1.2.1.47.1.1.1.1.7.1", "Chassis")
            .Text("1.3.6.1.2.1.47.1.1.1.1.11.1", "LAB0001").Text("1.3.6.1.2.1.47.1.1.1.1.13.1", "LAB-24P");
        mib.Number("1.3.6.1.2.1.47.1.1.1.1.5.1001", 10).Text("1.3.6.1.2.1.47.1.1.1.1.7.1001", "Gi1/0/1");

        mib.PoeSupply(370, 18);
        mib.PoePort(1, 3, 4).PoePort(2, 3, 3).PoePort(3, 2);
        mib.Number("1.3.6.1.4.1.9.9.402.1.2.1.7.1.1", 15_400, BerTag.Gauge32).Number("1.3.6.1.4.1.9.9.402.1.2.1.9.1.1", 11_200, BerTag.Gauge32);
        return agent;
    }

    public static SnmpRequestOptions To(FakeSnmpAgent agent) => new()
    {
        Target = Ipv4Address.Parse("127.0.0.1"),
        Port = agent.Port,
        Timeout = TimeSpan.FromSeconds(2),
    };
}

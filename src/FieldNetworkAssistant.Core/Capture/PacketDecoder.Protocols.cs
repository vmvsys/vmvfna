using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Capture;

/// <summary>DHCP, DNS, RTSP, HTTP, ONVIF, SSDP, SNMP, LLDP and CDP.</summary>
public sealed partial class PacketDecoder
{
    private static void Application(Builder b, bool tcp, int source, int destination, ReadOnlySpan<byte> payload)
    {
        bool On(int port) => source == port || destination == port;

        if (!tcp && (On(67) || On(68)) && payload.Length >= 240 && BinaryPrimitives.ReadUInt32BigEndian(payload[236..]) == 0x63825363)
        {
            Dhcp(b, payload);
        }
        else if (On(53) || (!tcp && (On(5353) || On(5355))))
        {
            Dns(b, tcp ? payload[2..] : payload, On(5353) ? "mDNS" : On(5355) ? "LLMNR" : "DNS");
        }
        else if (!tcp && (On(161) || On(162)))
        {
            Snmp(b, payload);
        }
        else if (!tcp && On(3702))
        {
            Discovery(b, payload);
        }
        else if (!tcp && On(1900))
        {
            var fields = b.Layer("SSDP");
            b.Info = FirstLine(payload);
            fields.Add(("Message", b.Info));
            foreach (var name in new[] { "NT", "ST", "LOCATION", "SERVER" })
            {
                if (Header(payload, name) is { } value)
                {
                    fields.Add((name, value));
                }
            }
        }
        else if (tcp)
        {
            Text(b, source, destination, payload);
        }
    }

    private static void Text(Builder b, int source, int destination, ReadOnlySpan<byte> payload)
    {
        var line = FirstLine(payload);
        if (line.Length == 0)
        {
            return;
        }

        var rtsp = line.Contains(" RTSP/1.", StringComparison.Ordinal) || line.StartsWith("RTSP/1.", StringComparison.Ordinal);
        var http = line.Contains(" HTTP/1.", StringComparison.Ordinal) || line.StartsWith("HTTP/1.", StringComparison.Ordinal);
        if (rtsp)
        {
            var fields = b.Layer("RTSP");
            b.Info = line;
            fields.Add(("Message", line));
            foreach (var name in new[] { "CSeq", "Session", "Transport", "Content-Type", "Server", "User-Agent" })
            {
                if (Header(payload, name) is { } value)
                {
                    fields.Add((name, value));
                }
            }
        }
        else if (http)
        {
            // ONVIF is SOAP over HTTP.
            var head = Encoding.ASCII.GetString(payload.Length > 4096 ? payload[..4096] : payload);
            var onvif = head.Contains("/onvif/", StringComparison.OrdinalIgnoreCase) || head.Contains("onvif.org", StringComparison.OrdinalIgnoreCase);
            var fields = b.Layer(onvif ? "ONVIF" : "HTTP");
            if (onvif)
            {
                b.Protocols.Add("http");
            }

            b.Info = line;
            fields.Add(("Message", line));
            foreach (var name in new[] { "Host", "Server", "Content-Type", "SOAPAction" })
            {
                if (Header(payload, name) is { } value)
                {
                    fields.Add((name, value));
                }
            }

            if (onvif && OnvifAction().Match(head) is { Success: true } action)
            {
                fields.Add(("Operation", action.Groups[1].Value));
                b.Info += " — " + action.Groups[1].Value;
            }
        }
        else if (source is 554 or 8554 || destination is 554 or 8554)
        {
            if (payload[0] == (byte)'$' && payload.Length >= 4)
            {
                b.Layer("RTSP");
                b.Info = $"Interleaved stream data, channel {payload[1]}";
            }
        }
    }

    private static void Discovery(Builder b, ReadOnlySpan<byte> payload)
    {
        var fields = b.Layer("WS-Discovery");
        var text = Encoding.UTF8.GetString(payload.Length > 16_384 ? payload[..16_384] : payload);
        var kind = new[] { "ProbeMatches", "ResolveMatches", "Probe", "Resolve", "Hello", "Bye" }
            .FirstOrDefault(k => text.Contains($"/discovery/{k}<", StringComparison.Ordinal)) ?? "message";
        var onvif = text.Contains("onvif", StringComparison.OrdinalIgnoreCase) || text.Contains("NetworkVideoTransmitter", StringComparison.Ordinal);
        if (onvif)
        {
            b.Protocols.Add("onvif");
        }

        b.Info = (onvif ? "ONVIF " : string.Empty) + kind;
        fields.Add(("Message", kind));
        if (XAddresses().Match(text) is { Success: true } address)
        {
            fields.Add(("XAddrs", Clean(Encoding.UTF8.GetBytes(address.Groups[1].Value))));
        }
    }

    private static void Dhcp(Builder b, ReadOnlySpan<byte> data)
    {
        var fields = b.Layer("DHCP");
        var transaction = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        var client = data[2] == 6 ? MacAddress.FromBytes(data.Slice(28, 6)).ToString() : null;
        var offered = Ip4(data.Slice(16, 4));
        fields.Add(("Transaction", "0x" + transaction.ToString("X8", CultureInfo.InvariantCulture)));
        if (client is not null)
        {
            fields.Add(("Client MAC", client));
        }

        if (Ip4(data.Slice(12, 4)) is var current && current != "0.0.0.0")
        {
            fields.Add(("Client address", current));
        }

        if (offered != "0.0.0.0")
        {
            fields.Add(("Offered address", offered));
        }

        var type = data[0] == 1 ? "Request" : "Reply";
        var options = data[240..];
        while (options.Length > 0 && options[0] != 255)
        {
            if (options[0] == 0)
            {
                options = options[1..];
                continue;
            }

            var code = options[0];
            var value = options.Slice(2, options[1]);
            switch (code)
            {
                case 53 when value.Length == 1:
                    type = value[0] switch { 1 => "Discover", 2 => "Offer", 3 => "Request", 4 => "Decline", 5 => "ACK", 6 => "NAK", 7 => "Release", 8 => "Inform", _ => type };
                    break;
                case 1 when value.Length == 4:
                    fields.Add(("Subnet mask", Ip4(value)));
                    break;
                case 3 or 6 when value.Length >= 4:
                    fields.Add((code == 3 ? "Router" : "DNS servers", Addresses(value)));
                    break;
                case 12:
                    fields.Add(("Host name", Clean(value)));
                    break;
                case 15:
                    fields.Add(("Domain", Clean(value)));
                    break;
                case 50 when value.Length == 4:
                    fields.Add(("Requested address", Ip4(value)));
                    break;
                case 51 when value.Length == 4:
                    fields.Add(("Lease time", BinaryPrimitives.ReadUInt32BigEndian(value).ToString(CultureInfo.InvariantCulture) + " s"));
                    break;
                case 54 when value.Length == 4:
                    fields.Add(("DHCP server", Ip4(value)));
                    break;
                case 60:
                    fields.Add(("Vendor class", Clean(value)));
                    break;
            }

            options = options[(2 + options[1])..];
        }

        fields.Insert(0, ("Message", type));
        b.Info = type + (offered != "0.0.0.0" ? " " + offered : string.Empty) + (client is not null ? " for " + client : string.Empty);

        static string Addresses(ReadOnlySpan<byte> value)
        {
            var list = new List<string>();
            for (var i = 0; i + 4 <= value.Length; i += 4)
            {
                list.Add(Ip4(value.Slice(i, 4)));
            }

            return string.Join(", ", list);
        }
    }

    private static void Dns(Builder b, ReadOnlySpan<byte> data, string protocol)
    {
        var fields = b.Layer("DNS", protocol);
        var flags = U16(data, 2);
        var response = (flags & 0x8000) != 0;
        var (questions, answers) = (U16(data, 4), U16(data, 6));
        var code = flags & 0x000F;
        fields.Add(("Identifier", "0x" + U16(data, 0).ToString("X4", CultureInfo.InvariantCulture)));
        fields.Add(("Kind", response ? "response" : "query"));
        var info = new StringBuilder(response ? "Response" : "Query");
        if (response && code != 0)
        {
            info.Append(code switch { 3 => " (no such name)", 2 => " (server failure)", 5 => " (refused)", _ => $" (code {code})" });
        }

        var offset = 12;
        for (var i = 0; i < Math.Min(questions, 16); i++)
        {
            var name = Name(data, ref offset);
            var type = TypeName(U16(data, offset));
            offset += 4;
            fields.Add(("Question", $"{type} {name}"));
            info.Append(' ').Append(type).Append(' ').Append(name);
        }

        for (var i = 0; i < Math.Min(answers, 32); i++)
        {
            var name = Name(data, ref offset);
            var type = U16(data, offset);
            var length = U16(data, offset + 8);
            offset += 10;
            var value = data.Slice(offset, length);
            var text = type switch
            {
                1 when length == 4 => Ip4(value),
                28 when length == 16 => new IPAddress(value).ToString(),
                5 or 12 or 2 => Target(data, offset),
                _ => $"{length} bytes",
            };
            offset += length;
            fields.Add(("Answer", $"{TypeName(type)} {name} = {text}"));
            if (i < 3)
            {
                info.Append(", ").Append(text);
            }
        }

        b.Info = info.ToString();

        static string Target(ReadOnlySpan<byte> data, int at) => Name(data, ref at);

        static string TypeName(int type) => type switch
        {
            1 => "A", 2 => "NS", 5 => "CNAME", 6 => "SOA", 12 => "PTR", 15 => "MX", 16 => "TXT", 28 => "AAAA", 33 => "SRV", 255 => "ANY",
            _ => "TYPE" + type.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>A domain name, following compression pointers only backwards, so that no loop is possible.</summary>
    private static string Name(ReadOnlySpan<byte> data, ref int offset)
    {
        var text = new StringBuilder();
        var position = offset;
        var lowest = offset;
        var jumped = false;
        while (true)
        {
            var length = data[position];
            if ((length & 0xC0) == 0xC0)
            {
                var target = ((length & 0x3F) << 8) | data[position + 1];
                if (target >= lowest)
                {
                    throw new ArgumentException("DNS name");
                }

                if (!jumped)
                {
                    offset = position + 2;
                    jumped = true;
                }

                (position, lowest) = (target, target);
                continue;
            }

            if (length == 0)
            {
                if (!jumped)
                {
                    offset = position + 1;
                }

                return text.Length == 0 ? "." : text.ToString();
            }

            if (length > 63 || text.Length + length > 255)
            {
                throw new ArgumentException("DNS name");
            }

            if (text.Length > 0)
            {
                text.Append('.');
            }

            text.Append(Clean(data.Slice(position + 1, length)));
            position += 1 + length;
        }
    }

    /// <summary>Only the version and the kind of request: the community string is a password.</summary>
    private static void Snmp(Builder b, ReadOnlySpan<byte> data)
    {
        var fields = b.Layer("SNMP");
        try
        {
            var message = new Snmp.BerReader(data.ToArray()).Enter();
            var version = message.Integer();
            var name = version switch { 0 => "v1", 1 => "v2c", 3 => "v3", _ => "?" };
            fields.Add(("Version", name));
            b.Info = "SNMP " + name;
            if (version is 0 or 1)
            {
                message.Octets();
                var kind = message.PeekTag() switch
                {
                    0xA0 => "get-request",
                    0xA1 => "get-next-request",
                    0xA2 => "response",
                    0xA3 => "set-request",
                    0xA4 or 0xA7 => "trap",
                    0xA5 => "get-bulk-request",
                    _ => "message",
                };
                fields.Add(("Request", kind));
                b.Info += " " + kind;
            }
        }
        catch (Snmp.SnmpFormatException)
        {
            b.Info = "SNMP [not readable]";
        }
    }

    private static void Lldp(Builder b, ReadOnlySpan<byte> data, DateTimeOffset time)
    {
        var fields = b.Layer("LLDP");
        var neighbor = new NeighborFrame { Protocol = "LLDP", SourceMac = b.SourceMac, Heard = time };
        var addresses = new List<string>();
        while (data.Length >= 2)
        {
            var header = U16(data, 0);
            var (type, length) = (header >> 9, header & 0x1FF);
            if (type == 0)
            {
                break;
            }

            var value = data.Slice(2, length);
            data = data[(2 + length)..];
            switch (type)
            {
                case 1:
                    neighbor = neighbor with { ChassisId = Identifier(value, 4, 5) };
                    fields.Add(("Chassis ID", neighbor.ChassisId!));
                    break;
                case 2:
                    neighbor = neighbor with { PortId = Identifier(value, 3, 4) };
                    fields.Add(("Port ID", neighbor.PortId!));
                    break;
                case 3:
                    neighbor = neighbor with { TimeToLive = U16(value, 0) };
                    fields.Add(("Time to live", Text(U16(value, 0)) + " s"));
                    break;
                case 4:
                    neighbor = neighbor with { PortDescription = Clean(value) };
                    fields.Add(("Port description", neighbor.PortDescription));
                    break;
                case 5:
                    neighbor = neighbor with { SystemName = Clean(value) };
                    fields.Add(("System name", neighbor.SystemName));
                    break;
                case 6:
                    neighbor = neighbor with { SystemDescription = Clean(value, 1024) };
                    fields.Add(("System description", neighbor.SystemDescription));
                    break;
                case 7 when value.Length >= 4:
                    string[] names = ["other", "repeater", "bridge", "wlan-access-point", "router", "telephone", "docsis", "station"];
                    var enabled = U16(value, 2);
                    neighbor = neighbor with { Capabilities = [.. names.Where((_, i) => (enabled & (1 << i)) != 0)] };
                    fields.Add(("Capabilities", string.Join(", ", neighbor.Capabilities)));
                    break;
                case 8 when value.Length >= 2:
                    var address = value.Slice(1, value[0]);
                    var shown = address[0] == 1 && address.Length == 5 ? Ip4(address[1..]) : address[0] == 2 && address.Length == 17 ? new IPAddress(address[1..]).ToString() : null;
                    if (shown is not null)
                    {
                        addresses.Add(shown);
                        fields.Add(("Management address", shown));
                    }

                    break;
                case 127 when value.Length >= 4:
                    var organisation = (value[0] << 16) | (value[1] << 8) | value[2];

                    // IEEE 802.1: port VLAN. TIA LLDP-MED: network policy of the voice application.
                    if (organisation == 0x0080C2 && value[3] == 1 && value.Length >= 6 && U16(value, 4) is > 0 and < 4095 and var vlan)
                    {
                        neighbor = neighbor with { Vlan = vlan };
                        fields.Add(("Port VLAN", Text(vlan)));
                    }
                    else if (organisation == 0x0012BB && value[3] == 2 && value.Length >= 8 && value[4] == 1)
                    {
                        var voice = ((value[5] & 0x1F) << 7) | (value[6] >> 1);
                        if (voice is > 0 and < 4095)
                        {
                            neighbor = neighbor with { VoiceVlan = voice };
                            fields.Add(("Voice VLAN", Text(voice)));
                        }
                    }

                    break;
            }
        }

        b.Neighbor = neighbor with { Addresses = addresses };
        b.Info = $"{neighbor.SystemName ?? neighbor.ChassisId} port {neighbor.PortDescription ?? neighbor.PortId}";
    }

    /// <summary>A chassis or port identifier, shown according to its subtype.</summary>
    private static string Identifier(ReadOnlySpan<byte> value, int macSubtype, int addressSubtype)
    {
        var subtype = value[0];
        var content = value[1..];
        return subtype == macSubtype && content.Length == 6 ? MacAddress.FromBytes(content).ToString()
            : subtype == addressSubtype && content.Length == 5 && content[0] == 1 ? Ip4(content[1..])
            : Clean(content);
    }

    private static void Cdp(Builder b, ReadOnlySpan<byte> data, DateTimeOffset time)
    {
        var fields = b.Layer("CDP");
        var neighbor = new NeighborFrame { Protocol = "CDP", SourceMac = b.SourceMac, TimeToLive = data[1], Heard = time };
        fields.Add(("Version", Text(data[0])));
        fields.Add(("Time to live", Text(data[1]) + " s"));
        var addresses = new List<string>();
        data = data[4..];
        while (data.Length >= 4)
        {
            var (type, length) = (U16(data, 0), U16(data, 2));
            if (length < 4)
            {
                throw new ArgumentException("CDP field");
            }

            var value = data.Slice(4, length - 4);
            data = data[length..];
            switch (type)
            {
                case 0x0001:
                    neighbor = neighbor with { SystemName = Clean(value) };
                    fields.Add(("Device ID", neighbor.SystemName));
                    break;
                case 0x0002 or 0x0016:
                    var count = BinaryPrimitives.ReadUInt32BigEndian(value);
                    var rest = value[4..];
                    for (var i = 0; i < Math.Min(count, 16u); i++)
                    {
                        var protocol = rest.Slice(2, rest[1]);
                        var size = U16(rest, 2 + protocol.Length);
                        var address = rest.Slice(4 + protocol.Length, size);
                        rest = rest[(4 + protocol.Length + size)..];

                        // NLPID 0xCC is IPv4.
                        if (protocol.Length == 1 && protocol[0] == 0xCC && size == 4 && !addresses.Contains(Ip4(address)))
                        {
                            addresses.Add(Ip4(address));
                            fields.Add(("Address", Ip4(address)));
                        }
                    }

                    break;
                case 0x0003:
                    neighbor = neighbor with { PortId = Clean(value) };
                    fields.Add(("Port ID", neighbor.PortId));
                    break;
                case 0x0004 when value.Length == 4:
                    var bits = BinaryPrimitives.ReadUInt32BigEndian(value);
                    string[] names = ["router", "transparent-bridge", "source-route-bridge", "switch", "host", "igmp", "repeater", "telephone"];
                    neighbor = neighbor with { Capabilities = [.. names.Where((_, i) => (bits & (1u << i)) != 0)] };
                    fields.Add(("Capabilities", string.Join(", ", neighbor.Capabilities)));
                    break;
                case 0x0005:
                    neighbor = neighbor with { SystemDescription = Clean(value, 1024) };
                    fields.Add(("Software version", neighbor.SystemDescription));
                    break;
                case 0x0006:
                    neighbor = neighbor with { Platform = Clean(value) };
                    fields.Add(("Platform", neighbor.Platform));
                    break;
                case 0x000A when value.Length >= 2:
                    neighbor = neighbor with { Vlan = U16(value, 0) };
                    fields.Add(("Native VLAN", Text(U16(value, 0))));
                    break;
                case 0x000B when value.Length >= 1:
                    fields.Add(("Duplex", value[0] == 1 ? "full" : "half"));
                    break;
                case 0x000E when value.Length >= 3:
                    neighbor = neighbor with { VoiceVlan = U16(value, 1) };
                    fields.Add(("Voice VLAN", Text(U16(value, 1))));
                    break;
            }
        }

        b.Neighbor = neighbor with { Addresses = addresses };
        b.Info = $"{neighbor.SystemName} port {neighbor.PortId}";
    }

    private static string FirstLine(ReadOnlySpan<byte> payload)
    {
        var end = payload.IndexOf((byte)'\n');
        var line = payload[..(end < 0 ? Math.Min(payload.Length, 200) : Math.Min(end, 400))];
        foreach (var c in line)
        {
            if (c is < 32 and not (byte)'\r' || c >= 127)
            {
                return string.Empty;
            }
        }

        return Clean(line, 300);
    }

    private static string? Header(ReadOnlySpan<byte> payload, string name)
    {
        var text = Encoding.UTF8.GetString(payload.Length > 4096 ? payload[..4096] : payload);
        foreach (var line in text.Split('\n').Skip(1))
        {
            if (line.Length <= 1)
            {
                break;
            }

            var colon = line.IndexOf(':');
            if (colon == name.Length && line.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                return Clean(Encoding.UTF8.GetBytes(line[(colon + 1)..]));
            }
        }

        return null;
    }

    [GeneratedRegex(@"<(?:[\w\-]+:)?Body[^>]*>\s*<(?:[\w\-]+:)?([A-Za-z]{3,60})[\s/>]")]
    private static partial Regex OnvifAction();

    [GeneratedRegex(@"XAddrs>\s*([^<]{1,500})<")]
    private static partial Regex XAddresses();
}

using System.Globalization;
using System.Text;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Capture;

public sealed record PacketLayer(string Name, IReadOnlyList<(string Name, string Value)> Fields);

/// <summary>What a switch or telephone said about itself in an LLDP or CDP frame heard on the cable.</summary>
public sealed record NeighborFrame
{
    /// <summary>"LLDP" or "CDP".</summary>
    public required string Protocol { get; init; }

    public MacAddress? SourceMac { get; init; }

    public string? ChassisId { get; init; }

    public string? PortId { get; init; }

    public string? PortDescription { get; init; }

    public string? SystemName { get; init; }

    public string? SystemDescription { get; init; }

    public string? Platform { get; init; }

    public IReadOnlyList<string> Capabilities { get; init; } = [];

    public IReadOnlyList<string> Addresses { get; init; } = [];

    /// <summary>The untagged VLAN of the port, as the neighbour states it.</summary>
    public int? Vlan { get; init; }

    public int? VoiceVlan { get; init; }

    public int? TimeToLive { get; init; }

    public DateTimeOffset Heard { get; init; }
}

public sealed record DecodedPacket
{
    public required int Number { get; init; }

    public required DateTimeOffset Time { get; init; }

    /// <summary>Length on the wire.</summary>
    public required int Length { get; init; }

    public string Source { get; init; } = string.Empty;

    public string Destination { get; init; } = string.Empty;

    /// <summary>The innermost protocol that was recognised.</summary>
    public string Protocol { get; init; } = string.Empty;

    public string Info { get; init; } = string.Empty;

    public MacAddress? SourceMac { get; init; }

    public MacAddress? DestinationMac { get; init; }

    public string? SourceIp { get; init; }

    public string? DestinationIp { get; init; }

    public int? SourcePort { get; init; }

    public int? DestinationPort { get; init; }

    public IReadOnlyList<int> Vlans { get; init; } = [];

    /// <summary>All protocols from the outside in, in lower case, for filtering.</summary>
    public IReadOnlyList<string> Protocols { get; init; } = [];

    public IReadOnlyList<PacketLayer> Layers { get; init; } = [];

    public NeighborFrame? Neighbor { get; init; }

    /// <summary>The kept bytes of the packet.</summary>
    public required byte[] Data { get; init; }

    /// <summary>Offset, bytes in hexadecimal and printable characters, sixteen per line.</summary>
    public string HexDump(int limit = 2048)
    {
        var text = new StringBuilder();
        var shown = Math.Min(Data.Length, limit);
        for (var offset = 0; offset < shown; offset += 16)
        {
            text.Append(offset.ToString("X4", CultureInfo.InvariantCulture)).Append("  ");
            for (var i = 0; i < 16; i++)
            {
                text.Append(offset + i < shown ? Data[offset + i].ToString("X2", CultureInfo.InvariantCulture) : "  ").Append(i == 7 ? "  " : " ");
            }

            text.Append(' ');
            for (var i = offset; i < Math.Min(offset + 16, shown); i++)
            {
                text.Append(Data[i] is >= 32 and < 127 ? (char)Data[i] : '.');
            }

            text.Append('\n');
        }

        if (shown < Data.Length)
        {
            text.Append("...\n");
        }

        return text.ToString();
    }
}

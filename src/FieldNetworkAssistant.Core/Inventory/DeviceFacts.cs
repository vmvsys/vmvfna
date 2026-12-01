using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Scanning;

namespace FieldNetworkAssistant.Core.Inventory;

// Facts collected automatically about a device. They are kept apart from what the user types (description, category,
// notes, favorite) and never contain credentials.

public sealed record OnvifService(string Namespace, string Address, string Version = "");

public sealed record OnvifFacts
{
    /// <summary>WS-Discovery endpoint reference; stable across address changes on most devices.</summary>
    public string EndpointReference { get; init; } = string.Empty;

    public IReadOnlyList<string> XAddrs { get; init; } = [];

    public IReadOnlyList<string> Types { get; init; } = [];

    public IReadOnlyList<string> Scopes { get; init; } = [];

    public string? Name { get; init; }

    public string? Hardware { get; init; }

    public string? Manufacturer { get; init; }

    public string? Model { get; init; }

    public string? FirmwareVersion { get; init; }

    public string? SerialNumber { get; init; }

    public IReadOnlyList<OnvifService> Services { get; init; } = [];

    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>The device refused to give its details without credentials.</summary>
    public bool DetailsRequireCredentials { get; init; }

    public DateTimeOffset Discovered { get; init; }

    public string? DeviceServiceUrl => XAddrs.Count > 0 ? XAddrs[0] : null;
}

public sealed record RtspFacts
{
    public int Port { get; init; } = 554;

    /// <summary>URL without user name, password or secret query values.</summary>
    public string Url { get; init; } = string.Empty;

    public bool EndpointDetected { get; init; }

    public bool OptionsSucceeded { get; init; }

    public bool DescribeSucceeded { get; init; }

    public bool AuthenticationRequired { get; init; }

    public string? Server { get; init; }

    public IReadOnlyList<string> Media { get; init; } = [];

    /// <summary>What arrived when the user asked to check that video comes through; empty when not checked.</summary>
    public IReadOnlyList<RtpReception> Reception { get; init; } = [];

    public DateTimeOffset Checked { get; init; }
}

/// <summary>Counts of the RTP packets received during a short check. Nothing of the picture is kept.</summary>
public sealed record RtpReception
{
    /// <summary>"TCP" or "UDP".</summary>
    public string Transport { get; init; } = string.Empty;

    public double Seconds { get; init; }

    public long Packets { get; init; }

    public long Bytes { get; init; }

    /// <summary>Packets missing according to the sequence numbers.</summary>
    public long Lost { get; init; }

    /// <summary>Pictures completed, judged by the marker bit; approximate.</summary>
    public long Frames { get; init; }

    public int? PayloadType { get; init; }

    public string? Codec { get; init; }

    /// <summary>Time from PLAY to the first packet.</summary>
    public long? FirstPacketMs { get; init; }

    public DateTimeOffset Checked { get; init; }

    public double KilobitsPerSecond => Seconds > 0 ? Bytes * 8 / 1000.0 / Seconds : 0;
}

/// <summary>The switch port a device was found on, from the tables read from the switches.</summary>
public sealed record SwitchPortFacts
{
    public string SwitchName { get; init; } = string.Empty;

    public string SwitchAddress { get; init; } = string.Empty;

    public string Port { get; init; } = string.Empty;

    public IReadOnlyList<int> Vlans { get; init; } = [];

    /// <summary>How far the tables support it.</summary>
    public Infrastructure.PortConfidence Confidence { get; init; }

    /// <summary>When the switch tables were read.</summary>
    public DateTimeOffset Checked { get; init; }
}

/// <summary>What a device reported over SNMP. The community or password used is never part of it.</summary>
public sealed record SnmpFacts
{
    /// <summary>"2c" or "3".</summary>
    public string Version { get; init; } = string.Empty;

    public int Port { get; init; } = 161;

    public string? Description { get; init; }

    public string? ObjectId { get; init; }

    public string? Name { get; init; }

    public string? Location { get; init; }

    public string? Contact { get; init; }

    public long? UpTimeSeconds { get; init; }

    public int? Services { get; init; }

    public int? Interfaces { get; init; }

    public DateTimeOffset Checked { get; init; }
}

/// <summary>An SNMP agent answered the question that needs no user name or password.</summary>
public sealed record SnmpAgentFacts
{
    public int Port { get; init; } = 161;

    public string EngineId { get; init; } = string.Empty;

    public DateTimeOffset Checked { get; init; }
}

/// <summary>What a device announced over SSDP and in its UPnP description.</summary>
public sealed record UpnpFacts
{
    public string? Server { get; init; }

    /// <summary>Description addresses as announced.</summary>
    public IReadOnlyList<string> Locations { get; init; } = [];

    /// <summary>Short device type names such as "InternetGatewayDevice".</summary>
    public IReadOnlyList<string> DeviceTypes { get; init; } = [];

    public string? FriendlyName { get; init; }

    public string? Manufacturer { get; init; }

    public string? ModelName { get; init; }

    public string? ModelNumber { get; init; }

    public string? SerialNumber { get; init; }

    public DateTimeOffset Discovered { get; init; }
}

public sealed record HttpFacts
{
    public int Port { get; init; }

    public bool Secure { get; init; }

    public int StatusCode { get; init; }

    public string? Server { get; init; }

    public string? Title { get; init; }

    /// <summary>Realm text of an authentication challenge.</summary>
    public string? Realm { get; init; }

    public DateTimeOffset Checked { get; init; }
}

/// <summary>One observation that supports a guess about the type of a device.</summary>
public sealed record FingerprintEvidence(string RuleId, string Category, double Weight, string Observed);

public sealed record FingerprintFacts
{
    /// <summary>Identifier of a category from the rule set, or "unknown".</summary>
    public string TypeId { get; init; } = "unknown";

    /// <summary>0..1. A guess is never certain, so the value stays below 1.</summary>
    public double Confidence { get; init; }

    public IReadOnlyList<FingerprintEvidence> Evidence { get; init; } = [];

    /// <summary>Another category explains the observations nearly as well.</summary>
    public string? CompetingTypeId { get; init; }

    public DateTimeOffset Determined { get; init; }
}

/// <summary>What the last scan that looked at the device saw.</summary>
public sealed record AvailabilityFacts(HostState State, long? PingMs, DateTimeOffset Observed);

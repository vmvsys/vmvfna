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

    public DateTimeOffset Checked { get; init; }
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

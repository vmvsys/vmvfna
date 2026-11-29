namespace FieldNetworkAssistant.Core.Snmp;

/// <summary>What a device says about itself in the standard "system" group.</summary>
public sealed record SnmpSystemInfo
{
    public string? Description { get; init; }

    public string? ObjectId { get; init; }

    public TimeSpan? UpTime { get; init; }

    public string? Contact { get; init; }

    public string? Name { get; init; }

    public string? Location { get; init; }

    /// <summary>The sysServices bit field: the protocol layers the device says it serves.</summary>
    public int? Services { get; init; }

    /// <summary>Number of network interfaces (ifNumber).</summary>
    public int? Interfaces { get; init; }

    public bool IsEmpty => Description is null && ObjectId is null && UpTime is null && Contact is null && Name is null && Location is null && Services is null && Interfaces is null;
}

public sealed record SnmpSystemResult(SnmpFailure Failure, SnmpSystemInfo? System, string Detail = "");

public static class SnmpSystemReader
{
    public const string Description = "1.3.6.1.2.1.1.1.0";
    public const string ObjectId = "1.3.6.1.2.1.1.2.0";
    public const string UpTime = "1.3.6.1.2.1.1.3.0";
    public const string Contact = "1.3.6.1.2.1.1.4.0";
    public const string Name = "1.3.6.1.2.1.1.5.0";
    public const string Location = "1.3.6.1.2.1.1.6.0";
    public const string Services = "1.3.6.1.2.1.1.7.0";
    public const string InterfaceCount = "1.3.6.1.2.1.2.1.0";

    public static readonly IReadOnlyList<string> Oids = [Description, ObjectId, UpTime, Contact, Name, Location, Services, InterfaceCount];

    public static async Task<SnmpSystemResult> ReadSystemAsync(this SnmpClient client, SnmpRequestOptions options, SnmpCredential credential, CancellationToken cancellationToken = default)
    {
        var response = await client.GetAsync(options, credential, Oids, cancellationToken).ConfigureAwait(false);
        return response.IsSuccess
            ? new(SnmpFailure.None, Parse(response.Bindings))
            : new(response.Failure, null, response.Detail);
    }

    public static SnmpSystemInfo Parse(IReadOnlyList<SnmpVarBind> bindings)
    {
        SnmpVarBind? Find(string oid) => bindings.FirstOrDefault(b => b.Oid == oid && b.HasValue);
        int? Count(string oid) => Find(oid)?.Number is { } n and >= 0 and <= int.MaxValue ? (int)n : null;

        return new SnmpSystemInfo
        {
            Description = Find(Description)?.Text,
            ObjectId = Find(ObjectId)?.Text,

            // TimeTicks are hundredths of a second.
            UpTime = Find(UpTime)?.Number is { } ticks and >= 0 ? TimeSpan.FromMilliseconds(ticks * 10d) : null,
            Contact = Find(Contact)?.Text,
            Name = Find(Name)?.Text,
            Location = Find(Location)?.Text,
            Services = Count(Services),
            Interfaces = Count(InterfaceCount),
        };
    }
}

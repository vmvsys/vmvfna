using FieldNetworkAssistant.Core.Security;

namespace FieldNetworkAssistant.Core.Snmp;

/// <summary>
/// A named way of reading devices. It holds no secret: community strings and passwords are kept by the operating
/// system and never written to the program's files.
/// </summary>
public sealed record SnmpProfile
{
    public const int MaxNameLength = 80;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Name { get; init; } = string.Empty;

    public SnmpVersion Version { get; init; }

    /// <summary>SNMPv3 only. Removed from exported site files.</summary>
    public string UserName { get; init; } = string.Empty;

    public SnmpAuthProtocol Auth { get; init; }

    public SnmpPrivProtocol Priv { get; init; }

    public string ContextName { get; init; } = string.Empty;

    public int Port { get; init; } = SnmpRequestOptions.DefaultPort;

    public int TimeoutMilliseconds { get; init; } = 2000;

    public int Retries { get; init; } = 1;

    public SnmpProfile Normalize() => this with
    {
        Id = Id is { Length: 32 } && Id.All(char.IsAsciiHexDigitLower) ? Id : Guid.NewGuid().ToString("N"),
        Name = Limit(Name, MaxNameLength).Trim(),
        UserName = Limit(UserName, 32),
        ContextName = Limit(ContextName, 32),
        Version = Enum.IsDefined(Version) ? Version : SnmpVersion.V2c,
        Auth = Enum.IsDefined(Auth) ? Auth : SnmpAuthProtocol.None,
        Priv = Enum.IsDefined(Priv) ? Priv : SnmpPrivProtocol.None,
        Port = Port is >= 1 and <= 65535 ? Port : SnmpRequestOptions.DefaultPort,
        TimeoutMilliseconds = Math.Clamp(TimeoutMilliseconds, 200, 30_000),
        Retries = Math.Clamp(Retries, 0, 5),
    };

    private static string Limit(string? text, int length) =>
        text is null ? string.Empty : text.Length <= length ? text : text[..length];
}

/// <summary>The form in which the secrets of a credential are handed to the protected storage.</summary>
public static class SnmpSecrets
{
    private const char Separator = '\u001f';
    private const string CommunityOwner = "community";

    public static DeviceCredential Encode(SnmpCredential credential) => credential.Version != SnmpVersion.V3
        ? new DeviceCredential(CommunityOwner, string.Join(Separator, credential.Version == SnmpVersion.V1 ? "1" : "2c", credential.Community))
        : new DeviceCredential(credential.UserName, string.Join(Separator, "3", credential.Auth, credential.Priv, credential.AuthPassword, credential.PrivPassword));

    /// <summary>The stored credential, or null when the entry has another shape.</summary>
    public static SnmpCredential? Decode(DeviceCredential saved)
    {
        var parts = saved.Password.Split(Separator);
        if (parts is ["1" or "2c", var community])
        {
            return new SnmpCredential { Version = parts[0] == "1" ? SnmpVersion.V1 : SnmpVersion.V2c, Community = community };
        }

        return parts is ["3", var auth, var priv, var authPassword, var privPassword]
            && Enum.TryParse<SnmpAuthProtocol>(auth, out var a) && Enum.IsDefined(a)
            && Enum.TryParse<SnmpPrivProtocol>(priv, out var p) && Enum.IsDefined(p)
            ? new SnmpCredential { Version = SnmpVersion.V3, UserName = saved.UserName, Auth = a, AuthPassword = authPassword, Priv = p, PrivPassword = privPassword }
            : null;
    }
}

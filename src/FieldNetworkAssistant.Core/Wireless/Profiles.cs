using System.Text;
using System.Xml;
using System.Xml.Linq;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.Core.Wireless;

/// <summary>Who a saved Wi-Fi profile belongs to.</summary>
public enum WifiProfileScope
{
    AllUsers,
    CurrentUser,

    /// <summary>Set by the organisation; Windows does not let it be changed.</summary>
    GroupPolicy,
}

public enum WifiProfileStatus
{
    Done,
    AlreadyExists,
    NotFound,
    AccessDenied,
    Failed,
}

public sealed record WifiProfileResult(WifiProfileStatus Status, string? Message = null)
{
    public static readonly WifiProfileResult Done = new(WifiProfileStatus.Done);

    public bool IsDone => Status == WifiProfileStatus.Done;
}

/// <summary>The description of a saved profile as Windows gives it out.</summary>
public sealed record WifiProfileRead(WifiProfileResult Result, string? Xml = null, WifiProfileScope Scope = WifiProfileScope.AllUsers)
{
    // The description may contain a password, which must not end up in a log by accident.
    public override string ToString() => $"WifiProfileRead {{ {Result.Status}, {Scope} }}";
}

/// <summary>A network Windows has saved.</summary>
public sealed record WifiProfile(string Name, WifiProfileScope Scope, string? Ssid = null, string? Security = null, bool? AutoConnect = null);

public sealed record WifiProfileList(IReadOnlyList<WifiProfile> Profiles, string? Problem = null);

/// <summary>Reading and removing saved profiles; also done by the elevated helper for profiles of all users.</summary>
public interface IWifiProfileStore
{
    /// <param name="withKey">Ask for the password in readable form, which Windows gives only to those allowed.</param>
    Task<WifiProfileRead> ReadProfileAsync(string adapterId, string name, bool withKey, CancellationToken cancellationToken = default);

    Task<WifiProfileResult> DeleteProfileAsync(string adapterId, string name, CancellationToken cancellationToken = default);
}

/// <summary>The kinds of network for which the program can create a profile from a name and a password.</summary>
public enum WifiJoinSecurity
{
    /// <summary>Enterprise sign-in, WEP and ad hoc networks are set up with the Windows settings.</summary>
    Unsupported,
    Open,
    EnhancedOpen,
    WpaPersonal,
    Wpa2Personal,
    Wpa3Personal,

    /// <summary>An access point that accepts WPA2 and WPA3.</summary>
    Wpa3Transition,
}

/// <summary>What is needed to save a new network.</summary>
public sealed record WifiJoin
{
    public required string Name { get; init; }

    /// <summary>The network name as sent over the air.</summary>
    public required byte[] Ssid { get; init; }

    public required WifiJoinSecurity Security { get; init; }

    public string? Password { get; init; }

    /// <summary>The access point offers only the older TKIP cipher.</summary>
    public bool Tkip { get; init; }

    public bool AutoConnect { get; init; }

    /// <summary>The network does not announce its name.</summary>
    public bool Hidden { get; init; }

    // Never the password.
    public override string ToString() => $"WifiJoin {{ {Name}, {Security} }}";
}

/// <summary>What a profile description says. The key is present only as far as Windows revealed it.</summary>
public sealed record WifiProfileDetails(string Name, string? Ssid, string Security, bool AutoConnect, string? Key, bool KeyIsProtected)
{
    public override string ToString() => $"WifiProfileDetails {{ {Name}, {Security} }}";
}

/// <summary>Writes and reads the XML in which Windows describes a Wi-Fi profile.</summary>
public static class WifiProfileXml
{
    public const int MaxSsidBytes = 32;

    private static readonly XNamespace V1 = "http://www.microsoft.com/networking/WLAN/profile/v1";
    private static readonly XNamespace V4 = "http://www.microsoft.com/networking/WLAN/profile/v4";

    public static WifiJoinSecurity SecurityFor(WifiAccessPoint accessPoint) => accessPoint.IsAdHoc
        ? WifiJoinSecurity.Unsupported
        : accessPoint.Security switch
        {
            "Open (no encryption)" => WifiJoinSecurity.Open,
            "Enhanced Open (OWE)" => WifiJoinSecurity.EnhancedOpen,
            "WPA-Personal" => WifiJoinSecurity.WpaPersonal,
            "WPA2-Personal" or "WPA/WPA2-Personal" => WifiJoinSecurity.Wpa2Personal,
            "WPA3-Personal" => WifiJoinSecurity.Wpa3Personal,
            "WPA2/WPA3-Personal" => WifiJoinSecurity.Wpa3Transition,
            _ => WifiJoinSecurity.Unsupported,
        };

    /// <summary>Whether only the older TKIP cipher is offered.</summary>
    public static bool NeedsTkip(WifiAccessPoint accessPoint) =>
        accessPoint.Details.Ciphers.Contains("TKIP")
        && !accessPoint.Details.Ciphers.Any(c => c.StartsWith("CCMP", StringComparison.Ordinal) || c.StartsWith("GCMP", StringComparison.Ordinal));

    public static bool NeedsPassword(WifiJoinSecurity security) =>
        security is WifiJoinSecurity.WpaPersonal or WifiJoinSecurity.Wpa2Personal or WifiJoinSecurity.Wpa3Personal or WifiJoinSecurity.Wpa3Transition;

    /// <summary>A raw key of 64 hexadecimal digits, which WPA and WPA2 accept instead of a passphrase.</summary>
    private static bool IsRawKey(WifiJoinSecurity security, string password) =>
        security is WifiJoinSecurity.WpaPersonal or WifiJoinSecurity.Wpa2Personal && password.Length == 64 && password.All(char.IsAsciiHexDigit);

    /// <summary>Why the details cannot be saved, or null.</summary>
    public static string? Check(WifiJoin join)
    {
        if (join.Security == WifiJoinSecurity.Unsupported)
        {
            return L.T("This kind of network is set up with the Windows settings.");
        }

        if (join.Ssid.Length is 0 or > MaxSsidBytes || join.Name.Length is 0 or > 255 || join.Name.Any(char.IsControl))
        {
            return L.T("Enter the network name: 1 to 32 bytes.");
        }

        if (!NeedsPassword(join.Security))
        {
            return null;
        }

        var password = join.Password ?? string.Empty;
        var passphrase = password.Length is >= 8 and <= 63 && password.All(c => c is >= ' ' and <= '~');
        return passphrase || IsRawKey(join.Security, password)
            ? null
            : L.T("A Wi-Fi password has 8 to 63 Latin letters, digits or symbols (WPA and WPA2 also accept 64 hexadecimal digits).");
    }

    /// <summary>The profile description for a checked <see cref="WifiJoin"/>. Text is escaped by the XML writer.</summary>
    public static string Build(WifiJoin join)
    {
        if (Check(join) is { } problem)
        {
            throw new ArgumentException(problem, nameof(join));
        }

        var (authentication, encryption) = join.Security switch
        {
            WifiJoinSecurity.Open => ("open", "none"),
            WifiJoinSecurity.EnhancedOpen => ("OWE", "AES"),
            WifiJoinSecurity.WpaPersonal => ("WPAPSK", join.Tkip ? "TKIP" : "AES"),
            WifiJoinSecurity.Wpa2Personal => ("WPA2PSK", join.Tkip ? "TKIP" : "AES"),
            _ => ("WPA3SAE", "AES"),
        };
        var authEncryption = new XElement(
            V1 + "authEncryption",
            new XElement(V1 + "authentication", authentication),
            new XElement(V1 + "encryption", encryption),
            new XElement(V1 + "useOneX", "false"));
        if (join.Security == WifiJoinSecurity.Wpa3Transition)
        {
            authEncryption.Add(new XElement(V4 + "transitionMode", "true"));
        }

        var security = new XElement(V1 + "security", authEncryption);
        if (NeedsPassword(join.Security))
        {
            security.Add(new XElement(
                V1 + "sharedKey",
                new XElement(V1 + "keyType", IsRawKey(join.Security, join.Password!) ? "networkKey" : "passPhrase"),
                new XElement(V1 + "protected", "false"),
                new XElement(V1 + "keyMaterial", join.Password)));
        }

        return new XElement(
            V1 + "WLANProfile",
            new XElement(V1 + "name", join.Name),
            new XElement(
                V1 + "SSIDConfig",
                new XElement(
                    V1 + "SSID",
                    new XElement(V1 + "hex", Convert.ToHexString(join.Ssid)),
                    new XElement(V1 + "name", Encoding.UTF8.GetString(join.Ssid))),
                new XElement(V1 + "nonBroadcast", join.Hidden ? "true" : "false")),
            new XElement(V1 + "connectionType", "ESS"),
            new XElement(V1 + "connectionMode", join.AutoConnect ? "auto" : "manual"),
            new XElement(V1 + "MSM", security)).ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Null when the text is not a profile description.</summary>
    public static WifiProfileDetails? Parse(string xml)
    {
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_000_000 };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            var root = XDocument.Load(reader).Root;
            if (root?.Name.LocalName != "WLANProfile")
            {
                return null;
            }

            // Matched by local name: versions of Windows put newer elements into newer namespaces.
            static XElement? Child(XElement? parent, string name) => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);
            var ssid = Child(Child(root, "SSIDConfig"), "SSID");
            var security = Child(Child(root, "MSM"), "security");
            var authEncryption = Child(security, "authEncryption");
            var key = Child(security, "sharedKey");
            var material = Child(key, "keyMaterial")?.Value;
            var isProtected = string.Equals(Child(key, "protected")?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            var name = Child(root, "name")?.Value;
            if (name is null)
            {
                return null;
            }

            return new WifiProfileDetails(
                name,
                Child(ssid, "name")?.Value,
                Describe(
                    Child(authEncryption, "authentication")?.Value.Trim(),
                    Child(authEncryption, "encryption")?.Value.Trim(),
                    string.Equals(Child(authEncryption, "transitionMode")?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)),
                string.Equals(Child(root, "connectionMode")?.Value.Trim(), "auto", StringComparison.OrdinalIgnoreCase),
                material,
                isProtected);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>The same English names the scan uses.</summary>
    private static string Describe(string? authentication, string? encryption, bool transition) => authentication switch
    {
        "open" => encryption == "WEP" ? "WEP" : "Open (no encryption)",
        "shared" => "WEP (shared key)",
        "WPA" => "WPA-Enterprise",
        "WPAPSK" => "WPA-Personal",
        "WPA2" => "WPA2-Enterprise",
        "WPA2PSK" => "WPA2-Personal",
        "WPA3" or "WPA3ENT192" => "WPA3-Enterprise 192-bit",
        "WPA3ENT" => "WPA3-Enterprise",
        "WPA3SAE" => transition ? "WPA2/WPA3-Personal" : "WPA3-Personal",
        "OWE" => "Enhanced Open (OWE)",
        _ => "Protected (type not recognised)",
    };
}

public enum WifiKeyState
{
    Found,

    /// <summary>The network has no shared password.</summary>
    NoKey,

    /// <summary>Windows reveals this password only to an administrator.</summary>
    NeedsElevation,
    Failed,
}

public sealed record WifiKey(WifiKeyState State, string? Key = null, string? Message = null)
{
    // Never the password.
    public override string ToString() => $"WifiKey {{ {State} }}";
}

/// <summary>The outcome of saving a new network and connecting to it.</summary>
public sealed record WifiJoinResult(bool Connected, bool ProfileExists = false, string? Message = null);

/// <summary>Actions on saved profiles, each only at the explicit request of the user.</summary>
public static class WifiProfiles
{
    public static async Task<WifiKey> ReadKeyAsync(IWifiProfileStore store, string adapterId, string name, CancellationToken cancellationToken = default)
    {
        var read = await store.ReadProfileAsync(adapterId, name, withKey: true, cancellationToken).ConfigureAwait(false);
        if (read.Result.Status == WifiProfileStatus.AccessDenied)
        {
            return new(WifiKeyState.NeedsElevation);
        }

        if (!read.Result.IsDone || read.Xml is null || WifiProfileXml.Parse(read.Xml) is not { } details)
        {
            return new(WifiKeyState.Failed, Message: read.Result.Message ?? L.T("Windows did not return the saved profile."));
        }

        return details.Key is null ? new(WifiKeyState.NoKey)
            : details.KeyIsProtected ? new(WifiKeyState.NeedsElevation)
            : new(WifiKeyState.Found, details.Key);
    }

    /// <summary>
    /// Saves a profile and connects through it. A profile that did not lead to a connection is removed again, and a
    /// replaced one is put back, so that a mistyped password leaves nothing behind.
    /// </summary>
    /// <param name="replace">The user agreed to replace the saved profile of this name.</param>
    public static async Task<WifiJoinResult> JoinAsync(IWirelessScanner wifi, string adapterId, WifiJoin join, bool replace, CancellationToken cancellationToken = default)
    {
        if (WifiProfileXml.Check(join) is { } problem)
        {
            return new(false, Message: problem);
        }

        // A new profile belongs to the user who creates it: no administrator rights, nobody else is affected.
        var scope = WifiProfileScope.CurrentUser;
        string? previous = null;
        if (replace)
        {
            var old = await wifi.ReadProfileAsync(adapterId, join.Name, withKey: false, cancellationToken).ConfigureAwait(false);
            if (old.Result.IsDone && old.Xml is not null)
            {
                if (old.Scope == WifiProfileScope.GroupPolicy)
                {
                    return new(false, Message: L.T("This profile is set by your organisation and cannot be changed."));
                }

                (previous, scope) = (old.Xml, old.Scope);

                // A new password does not change whether Windows connects by itself.
                join = join with { AutoConnect = WifiProfileXml.Parse(old.Xml)?.AutoConnect ?? join.AutoConnect };
            }
            else if (old.Result.Status != WifiProfileStatus.NotFound)
            {
                return new(false, Message: old.Result.Message ?? L.T("Windows did not return the saved profile."));
            }
        }

        var saved = await wifi.SaveProfileAsync(adapterId, WifiProfileXml.Build(join), scope, previous is not null, cancellationToken).ConfigureAwait(false);
        if (saved.Status == WifiProfileStatus.AlreadyExists && !replace)
        {
            return new(false, ProfileExists: true);
        }

        if (!saved.IsDone)
        {
            return new(false, Message: saved.Status == WifiProfileStatus.AccessDenied
                ? L.T("Windows does not let your account change this profile. Change it with the Windows settings.")
                : saved.Message ?? L.T("Windows did not save the profile."));
        }

        var connected = false;
        string? failure = null;
        try
        {
            failure = await wifi.ConnectAsync(adapterId, join.Name, cancellationToken).ConfigureAwait(false);
            connected = failure is null;
        }
        finally
        {
            if (!connected)
            {
                // Also when cancelled or after an error: nothing half done stays in Windows.
                var undone = previous is null
                    ? await wifi.DeleteProfileAsync(adapterId, join.Name, CancellationToken.None).ConfigureAwait(false)
                    : await wifi.SaveProfileAsync(adapterId, previous, scope, true, CancellationToken.None).ConfigureAwait(false);
                var note = !undone.IsDone
                    ? L.F("The profile '{0}' could not be restored or removed; check the saved networks.", join.Name)
                    : previous is null ? L.T("The new profile was removed again.") : L.T("The previous profile was restored.");
                failure = failure is null ? note : failure + " " + note;
            }
        }

        return new(connected, Message: failure);
    }
}

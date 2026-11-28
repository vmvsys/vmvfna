using System.Globalization;
using System.Text.RegularExpressions;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Security;

namespace FieldNetworkAssistant.Core.Rtsp;

/// <summary>An RTSP address. A user name and password typed into it are taken out and kept separately.</summary>
public sealed partial record RtspUrl
{
    public const int DefaultPort = 554;

    public required string Host { get; init; }

    public int Port { get; init; } = DefaultPort;

    /// <summary>Path and query, starting with "/".</summary>
    public string PathAndQuery { get; init; } = "/";

    public DeviceCredential? Embedded { get; init; }

    /// <summary>The address as sent to the device: never with a user name or password in front of the host.</summary>
    public string RequestUrl => For(Host);

    /// <summary>Safe to show, log and export: secret values inside the path or query are replaced.</summary>
    public string Display => Redact(RequestUrl);

    public override string ToString() => Display;

    private string For(string host) =>
        string.Create(CultureInfo.InvariantCulture, $"rtsp://{host}:{Port}{PathAndQuery}");

    public static string Compose(string host, int port, string? path)
    {
        var suffix = (path ?? string.Empty).Trim();
        if (suffix.Length > 0 && suffix[0] != '/')
        {
            suffix = "/" + suffix;
        }

        return string.Create(CultureInfo.InvariantCulture, $"rtsp://{host.Trim()}:{port}{(suffix.Length == 0 ? "/" : suffix)}");
    }

    public static bool TryParse(string? text, out RtspUrl url, out string error)
    {
        url = new RtspUrl { Host = string.Empty };
        error = L.T("Enter an address such as rtsp://192.168.1.64:554/stream1.");
        var value = (text ?? string.Empty).Trim();
        if (value.Length is 0 or > 2048 || value.Any(c => char.IsControl(c) || c == ' '))
        {
            return false;
        }

        if (!value.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
        {
            error = value.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase)
                ? L.T("Encrypted RTSP (rtsps) is not supported.")
                : error;
            return false;
        }

        var rest = value["rtsp://".Length..];
        var slash = rest.IndexOfAny(['/', '?']);

        // Passwords may contain "@" or "/"; the host starts after the last "@" that precedes the path.
        var at = rest.LastIndexOf('@');
        DeviceCredential? credential = null;
        if (at >= 0 && (slash < 0 || at < slash || !rest[at..].Contains('=', StringComparison.Ordinal)))
        {
            var info = rest[..at];
            var colon = info.IndexOf(':');
            var user = Uri.UnescapeDataString(colon < 0 ? info : info[..colon]);
            var password = colon < 0 ? string.Empty : Uri.UnescapeDataString(info[(colon + 1)..]);
            credential = user.Length > 0 ? new DeviceCredential(user, password) : null;
            rest = rest[(at + 1)..];
            slash = rest.IndexOfAny(['/', '?']);
        }

        var authority = slash < 0 ? rest : rest[..slash];
        var path = slash < 0 ? "/" : rest[slash..];
        if (path[0] == '?')
        {
            path = "/" + path;
        }

        var port = DefaultPort;
        var separator = authority.LastIndexOf(':');
        if (separator >= 0)
        {
            if (!int.TryParse(authority[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            {
                error = L.T("The port must be a number from 1 to 65535.");
                return false;
            }

            authority = authority[..separator];
        }

        var kind = Uri.CheckHostName(authority);
        if (kind is not (UriHostNameType.Dns or UriHostNameType.IPv4)
            || (authority.All(c => char.IsAsciiDigit(c) || c == '.') && !Net.Ipv4Address.TryParse(authority, out _)))
        {
            error = L.T("Enter a valid IPv4 address or host name.");
            return false;
        }

        url = new RtspUrl { Host = authority, Port = port, PathAndQuery = path, Embedded = credential };
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// Replaces user names, passwords and tokens wherever cameras put them: before the host, in the query, or inside
    /// the path (for example "/user=admin_password=x_channel=1").
    /// </summary>
    public static string Redact(string text)
    {
        var result = UserInfo().Replace(text, "$1***@");
        return SecretValue().Replace(result, "$1=***");
    }

    [GeneratedRegex(@"(rtsps?://|https?://)[^/\s]*@", RegexOptions.IgnoreCase)]
    private static partial Regex UserInfo();

    // The value ends at the usual separators; "_" separates parameters in the path style some cameras use.
    [GeneratedRegex(@"(?<![A-Za-z])(user|username|usr|loginuse|loginpas|pass|password|passwd|pwd|token|auth|key|sessionid|secret)=[^&_/?;\s""']*", RegexOptions.IgnoreCase)]
    private static partial Regex SecretValue();
}

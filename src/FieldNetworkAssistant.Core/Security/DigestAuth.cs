using System.Security.Cryptography;
using System.Text;

namespace FieldNetworkAssistant.Core.Security;

/// <summary>A "WWW-Authenticate" challenge.</summary>
public sealed record AuthChallenge(string Scheme, IReadOnlyDictionary<string, string> Parameters)
{
    public bool IsDigest => Scheme.Equals("Digest", StringComparison.OrdinalIgnoreCase);

    public bool IsBasic => Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase);

    public string? Realm => Parameters.GetValueOrDefault("realm");

    /// <summary>Parses one challenge such as: Digest realm="x", nonce="y", qop="auth,auth-int".</summary>
    public static AuthChallenge? Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        var text = header.Trim();
        var space = text.IndexOf(' ');
        var scheme = space < 0 ? text : text[..space];
        if (scheme.Length is 0 or > 32 || !scheme.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            return null;
        }

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = space < 0 ? text.Length : space + 1;
        while (i < text.Length)
        {
            while (i < text.Length && (text[i] is ' ' or ',' or '\t'))
            {
                i++;
            }

            var equals = text.IndexOf('=', i);
            if (equals < 0)
            {
                break;
            }

            var name = text[i..equals].Trim();
            i = equals + 1;
            var value = new StringBuilder();
            if (i < text.Length && text[i] == '"')
            {
                for (i++; i < text.Length && text[i] != '"'; i++)
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                    }

                    value.Append(text[i]);
                }

                i++;
            }
            else
            {
                for (; i < text.Length && text[i] != ','; i++)
                {
                    value.Append(text[i]);
                }
            }

            parameters.TryAdd(name, value.ToString().Trim());
        }

        return new AuthChallenge(scheme, parameters);
    }

    /// <summary>The strongest challenge: Digest before Basic, SHA-256 before MD5.</summary>
    public static AuthChallenge? Strongest(IEnumerable<string> headers) =>
        headers.Select(Parse)
            .Where(c => c is not null && (c.IsDigest ? DigestAuth.Supports(c) : c.IsBasic))
            .OrderByDescending(c => c!.IsDigest)
            .ThenByDescending(c => c!.Parameters.GetValueOrDefault("algorithm")?.StartsWith("SHA-256", StringComparison.OrdinalIgnoreCase) == true)
            .FirstOrDefault();
}

/// <summary>HTTP / RTSP Digest access authentication (RFC 7616 and the older RFC 2069 form used by many cameras).</summary>
public static class DigestAuth
{
    public static bool Supports(AuthChallenge challenge) =>
        challenge.Parameters.ContainsKey("nonce")
        && (challenge.Parameters.GetValueOrDefault("algorithm") ?? "MD5").ToUpperInvariant() is "MD5" or "MD5-SESS" or "SHA-256" or "SHA-256-SESS"
        && (!challenge.Parameters.TryGetValue("qop", out var qop) || Qops(qop).Contains("auth"));

    /// <summary>The value of the Authorization header.</summary>
    public static string Authorize(AuthChallenge challenge, DeviceCredential credential, string method, string uri, string? clientNonce = null, int count = 1)
    {
        if (challenge.IsBasic)
        {
            return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credential.UserName}:{credential.Password}"));
        }

        var algorithm = challenge.Parameters.GetValueOrDefault("algorithm");
        var upper = (algorithm ?? "MD5").ToUpperInvariant();
        string Hash(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
#pragma warning disable CA5351 // MD5 is what the protocol and the devices require; it is not used to protect stored data.
            var digest = upper.StartsWith("SHA-256", StringComparison.Ordinal) ? SHA256.HashData(bytes) : MD5.HashData(bytes);
#pragma warning restore CA5351
            return Convert.ToHexStringLower(digest);
        }

        var realm = challenge.Realm ?? string.Empty;
        var nonce = challenge.Parameters["nonce"];
        clientNonce ??= Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var a1 = Hash($"{credential.UserName}:{realm}:{credential.Password}");
        if (upper.EndsWith("-SESS", StringComparison.Ordinal))
        {
            a1 = Hash($"{a1}:{nonce}:{clientNonce}");
        }

        var a2 = Hash($"{method}:{uri}");
        var useQop = challenge.Parameters.TryGetValue("qop", out var offered) && Qops(offered).Contains("auth");
        var counter = count.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        var response = useQop ? Hash($"{a1}:{nonce}:{counter}:{clientNonce}:auth:{a2}") : Hash($"{a1}:{nonce}:{a2}");

        var header = new StringBuilder("Digest ")
            .Append("username=\"").Append(Quote(credential.UserName)).Append("\", realm=\"").Append(Quote(realm))
            .Append("\", nonce=\"").Append(Quote(nonce)).Append("\", uri=\"").Append(Quote(uri))
            .Append("\", response=\"").Append(response).Append('"');
        if (algorithm is not null)
        {
            header.Append(", algorithm=").Append(algorithm);
        }

        if (challenge.Parameters.TryGetValue("opaque", out var opaque))
        {
            header.Append(", opaque=\"").Append(Quote(opaque)).Append('"');
        }

        if (useQop)
        {
            header.Append(", qop=auth, nc=").Append(counter).Append(", cnonce=\"").Append(clientNonce).Append('"');
        }

        return header.ToString();
    }

    private static string[] Qops(string value) => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    // Quotes and line breaks must not be able to add headers or parameters.
    private static string Quote(string text) =>
        text.Replace("\r", string.Empty).Replace("\n", string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
}

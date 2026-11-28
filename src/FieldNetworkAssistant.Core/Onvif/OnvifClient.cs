using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Security;

namespace FieldNetworkAssistant.Core.Onvif;

public enum OnvifAccess
{
    Ok,

    /// <summary>The device wants credentials, or rejected the ones given.</summary>
    NotAuthorized,

    /// <summary>The device did not answer or answered with something else.</summary>
    Failed,
}

public sealed record OnvifDetails
{
    /// <summary>Result of GetDeviceInformation.</summary>
    public OnvifAccess Information { get; init; } = OnvifAccess.Failed;

    public string? Manufacturer { get; init; }

    public string? Model { get; init; }

    public string? FirmwareVersion { get; init; }

    public string? SerialNumber { get; init; }

    public string? HardwareId { get; init; }

    public IReadOnlyList<OnvifService> Services { get; init; } = [];

    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>The clock of the device, when it tells it.</summary>
    public DateTimeOffset? DeviceTime { get; init; }

    /// <summary>Set when nothing could be read at all.</summary>
    public string? Error { get; init; }
}

public sealed record OnvifClientOptions
{
    /// <summary>Address of the chosen interface; connections are made from it.</summary>
    public Ipv4Address? Source { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// The few read-only calls of the ONVIF device service used to identify a device. Requests go only to the address
/// that was discovered, redirects are not followed, and passwords are never sent in a readable form.
/// </summary>
public sealed class OnvifClient(IAppLog? log = null)
{
    private const int MaxResponseBytes = 512 * 1024;
    private const string DeviceNamespace = "http://www.onvif.org/ver10/device/wsdl";

    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Device = DeviceNamespace;
    private static readonly XNamespace Security = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    private static readonly XNamespace Utility = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";

    private const string PasswordDigest = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest";
    private const string Base64Encoding = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary";

    private readonly IAppLog _log = log ?? NullLog.Instance;

    /// <summary>True when the URL is plain HTTP(S) on exactly that IPv4 address, so contacting it cannot leak data elsewhere.</summary>
    public static bool IsOnDevice(string url, Ipv4Address device) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && uri.UserInfo.Length == 0
        && Ipv4Address.TryParse(uri.Host, out var host)
        && host == device;

    public async Task<OnvifDetails> GetDetailsAsync(Ipv4Address device, string serviceUrl, DeviceCredential? credential, OnvifClientOptions options, CancellationToken cancellationToken = default)
    {
        if (!IsOnDevice(serviceUrl, device))
        {
            return new OnvifDetails { Error = "The service address does not belong to the device; it was not contacted." };
        }

        using var http = CreateClient(options);
        var url = new Uri(serviceUrl);
        var details = new OnvifDetails();
        try
        {
            // Allowed without credentials by the specification, and needed to sign later requests with the device's clock.
            var time = await CallAsync(http, url, new XElement(Device + "GetSystemDateAndTime"), null, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            var deviceTime = time.Body is null ? null : ParseDeviceTime(time.Body);
            var offset = deviceTime is { } t ? t - DateTimeOffset.UtcNow : TimeSpan.Zero;

            var information = await ReadAsync(http, url, new XElement(Device + "GetDeviceInformation"), credential, offset, cancellationToken).ConfigureAwait(false);
            var services = await ReadAsync(http, url, new XElement(Device + "GetServices", new XElement(Device + "IncludeCapability", "false")), credential, offset, cancellationToken).ConfigureAwait(false);
            var capabilities = await ReadAsync(http, url, new XElement(Device + "GetCapabilities", new XElement(Device + "Category", "All")), credential, offset, cancellationToken).ConfigureAwait(false);

            details = details with
            {
                DeviceTime = deviceTime,
                Information = information.Access,
                Manufacturer = Text(information.Body, "Manufacturer"),
                Model = Text(information.Body, "Model"),
                FirmwareVersion = Text(information.Body, "FirmwareVersion"),
                SerialNumber = Text(information.Body, "SerialNumber"),
                HardwareId = Text(information.Body, "HardwareId"),
                Services = ParseServices(services.Body),
                Capabilities = ParseCapabilities(capabilities.Body),
            };
            if (time.Access == OnvifAccess.Failed && information.Access == OnvifAccess.Failed && services.Access == OnvifAccess.Failed)
            {
                details = details with { Error = information.Error ?? services.Error ?? "The device did not answer ONVIF requests." };
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _log.Warn("ONVIF device service did not answer", ("device", device), ("reason", ex.Message));
            details = details with { Error = ex is OperationCanceledException ? "Timed out" : ex.Message };
        }

        return details;
    }

    private static HttpClient CreateClient(OnvifClientOptions options)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = options.Timeout,
            ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    if (options.Source is { } source)
                    {
                        socket.Bind(new IPEndPoint(source.ToIPAddress(), 0));
                    }

                    await socket.ConnectAsync(context.DnsEndPoint, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };

        // Cameras use self-signed certificates. No readable password is ever sent over this connection.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        return new HttpClient(handler) { Timeout = options.Timeout, MaxResponseContentBufferSize = MaxResponseBytes };
    }

    private sealed record Reply(OnvifAccess Access, XElement? Body, string? Error = null, AuthChallenge? Challenge = null);

    /// <summary>Calls without credentials first, and signs the request only when the device asks.</summary>
    private static async Task<Reply> ReadAsync(HttpClient http, Uri url, XElement operation, DeviceCredential? credential, TimeSpan offset, CancellationToken cancellationToken)
    {
        var reply = await CallAsync(http, url, operation, null, offset, cancellationToken).ConfigureAwait(false);
        if (reply.Access != OnvifAccess.NotAuthorized || credential is null)
        {
            return reply;
        }

        // The WS-Security token and HTTP digest, whichever the device uses; one attempt with the given password.
        var signed = await CallAsync(http, url, operation, credential, offset, cancellationToken).ConfigureAwait(false);
        if (signed.Access == OnvifAccess.NotAuthorized && signed.Challenge is { IsDigest: true } challenge)
        {
            signed = await CallAsync(http, url, operation, null, offset, cancellationToken, DigestAuth.Authorize(challenge, credential, "POST", url.PathAndQuery)).ConfigureAwait(false);
        }

        return signed;
    }

    private static async Task<Reply> CallAsync(HttpClient http, Uri url, XElement operation, DeviceCredential? credential, TimeSpan offset, CancellationToken cancellationToken, string? authorization = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(BuildEnvelope(operation, credential, DateTimeOffset.UtcNow + offset), Encoding.UTF8, "application/soap+xml"),
        };
        request.Headers.TryAddWithoutValidation("User-Agent", BuildInfo.ProductName);
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var body = SafeXml.Load(content)?.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Body");

        var challenge = response.Headers.TryGetValues("WWW-Authenticate", out var challenges) ? AuthChallenge.Strongest(challenges) : null;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return new Reply(OnvifAccess.NotAuthorized, null, "HTTP 401", challenge);
        }

        if (body?.Elements().FirstOrDefault(e => e.Name.LocalName == "Fault") is { } fault)
        {
            var text = fault.Value;
            var denied = text.Contains("NotAuthorized", StringComparison.OrdinalIgnoreCase)
                         || text.Contains("not authorized", StringComparison.OrdinalIgnoreCase)
                         || text.Contains("FailedAuthentication", StringComparison.OrdinalIgnoreCase);
            return new Reply(denied ? OnvifAccess.NotAuthorized : OnvifAccess.Failed, null, "SOAP fault", challenge);
        }

        return response.IsSuccessStatusCode && body is not null
            ? new Reply(OnvifAccess.Ok, body)
            : new Reply(OnvifAccess.Failed, null, $"HTTP {(int)response.StatusCode}");
    }

    public static string BuildEnvelope(XElement operation, DeviceCredential? credential, DateTimeOffset created, byte[]? nonce = null)
    {
        var envelope = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", Soap.NamespaceName));
        if (credential is not null)
        {
            nonce ??= RandomNumberGenerator.GetBytes(16);
            var stamp = created.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            envelope.Add(new XElement(
                Soap + "Header",
                new XElement(
                    Security + "Security",
                    new XAttribute(Soap + "mustUnderstand", "1"),
                    new XElement(
                        Security + "UsernameToken",
                        new XElement(Security + "Username", credential.UserName),
                        new XElement(Security + "Password", new XAttribute("Type", PasswordDigest), Digest(nonce, stamp, credential.Password)),
                        new XElement(Security + "Nonce", new XAttribute("EncodingType", Base64Encoding), Convert.ToBase64String(nonce)),
                        new XElement(Utility + "Created", stamp)))));
        }

        envelope.Add(new XElement(Soap + "Body", operation));
        return envelope.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Base64(SHA-1(nonce + created + password)), as the WS-Security UsernameToken profile defines it.</summary>
    public static string Digest(byte[] nonce, string created, string password)
    {
#pragma warning disable CA5350 // SHA-1 is required by the ONVIF / WS-Security protocol.
        return Convert.ToBase64String(SHA1.HashData([.. nonce, .. Encoding.UTF8.GetBytes(created + password)]));
#pragma warning restore CA5350
    }

    private static string? Text(XElement? body, string name)
    {
        var value = body?.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
        var clean = value is null ? string.Empty : WsDiscovery.Printable(value);
        return clean.Length == 0 ? null : clean;
    }

    private static DateTimeOffset? ParseDeviceTime(XElement body)
    {
        var utc = body.Descendants().FirstOrDefault(e => e.Name.LocalName == "UTCDateTime");
        int? Part(string name) => int.TryParse(utc?.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
        if (Part("Year") is not { } year || Part("Month") is not { } month || Part("Day") is not { } day
            || Part("Hour") is not { } hour || Part("Minute") is not { } minute || Part("Second") is not { } second)
        {
            return null;
        }

        try
        {
            return new DateTimeOffset(year, month, day, hour, minute, Math.Min(second, 59), TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static List<OnvifService> ParseServices(XElement? body) =>
        body?.Descendants()
            .Where(e => e.Name.LocalName == "Service")
            .Select(s =>
            {
                string Value(string name) => WsDiscovery.Printable(s.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? string.Empty);
                var version = s.Elements().FirstOrDefault(e => e.Name.LocalName == "Version");
                var text = version is null
                    ? string.Empty
                    : WsDiscovery.Printable(string.Join('.', version.Elements().Select(e => e.Value.Trim())));
                return new OnvifService(Value("Namespace"), Value("XAddr"), text);
            })
            .Where(s => s.Namespace.Length > 0)
            .Take(32)
            .ToList() ?? [];

    private static List<string> ParseCapabilities(XElement? body)
    {
        var capabilities = body?.Descendants().FirstOrDefault(e => e.Name.LocalName == "Capabilities");
        if (capabilities is null)
        {
            return [];
        }

        // Categories are the direct children; further ones sit inside <Extension>.
        return capabilities.Elements()
            .SelectMany(e => e.Name.LocalName == "Extension" ? e.Elements() : [e])
            .Select(e => e.Name.LocalName)
            .Where(n => n != "Extension")
            .Distinct(StringComparer.Ordinal)
            .Take(32)
            .ToList();
    }
}

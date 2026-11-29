using System.Net;
using System.Net.Sockets;
using System.Xml.Linq;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Onvif;

namespace FieldNetworkAssistant.Core.Ssdp;

/// <summary>The root device of a UPnP description document. Self-reported.</summary>
public sealed record UpnpDescription
{
    public string? FriendlyName { get; init; }

    public string? Manufacturer { get; init; }

    public string? ModelName { get; init; }

    public string? ModelNumber { get; init; }

    public string? ModelDescription { get; init; }

    public string? SerialNumber { get; init; }

    public string? DeviceType { get; init; }

    public string? Udn { get; init; }

    public string? PresentationUrl { get; init; }

    /// <summary>Set when the document could not be read.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// Reads the description a device offers. The request goes only to the address that answered the search, without
/// credentials, and redirects are not followed.
/// </summary>
public sealed class UpnpDescriptionClient(IAppLog? log = null)
{
    private const int MaxDocumentBytes = 256 * 1024;

    private readonly IAppLog _log = log ?? NullLog.Instance;

    public async Task<UpnpDescription> GetAsync(Ipv4Address device, string url, Ipv4Address? source, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (!OnvifClient.IsOnDevice(url, device))
        {
            return new UpnpDescription { Error = "The description address does not belong to the device; it was not contacted." };
        }

        var limit = timeout ?? TimeSpan.FromSeconds(5);
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = limit,
            ConnectCallback = async (context, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    if (source is { } from)
                    {
                        socket.Bind(new IPEndPoint(from.ToIPAddress(), 0));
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

        // Devices use self-signed certificates. Nothing secret is sent.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var http = new HttpClient(handler) { Timeout = limit, MaxResponseContentBufferSize = MaxDocumentBytes };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BuildInfo.ProductName);
        try
        {
            using var response = await http.GetAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new UpnpDescription { Error = $"HTTP {(int)response.StatusCode}" };
            }

            return Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _log.Warn("A UPnP description could not be read", ("device", device), ("reason", ex.Message));
            return new UpnpDescription { Error = ex is OperationCanceledException ? "Timed out" : ex.Message };
        }
    }

    public static UpnpDescription Parse(byte[] content)
    {
        var root = SafeXml.Load(content, MaxDocumentBytes)?.Root;
        var device = root?.Name.LocalName == "root" ? Child(root, "device") : null;
        if (device is null)
        {
            return new UpnpDescription { Error = "The answer is not a UPnP device description." };
        }

        string? Text(string name)
        {
            var value = Child(device, name)?.Value;
            if (value is null)
            {
                return null;
            }

            var clean = new string(value.Where(c => !char.IsControl(c)).Take(512).ToArray()).Trim();
            return clean.Length == 0 ? null : clean;
        }

        return new UpnpDescription
        {
            FriendlyName = Text("friendlyName"),
            Manufacturer = Text("manufacturer"),
            ModelName = Text("modelName"),
            ModelNumber = Text("modelNumber"),
            ModelDescription = Text("modelDescription"),
            SerialNumber = Text("serialNumber"),
            DeviceType = Text("deviceType"),
            Udn = Text("UDN"),
            PresentationUrl = Text("presentationURL"),
        };
    }

    // Direct children only: a description may contain further embedded devices.
    private static XElement? Child(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);
}

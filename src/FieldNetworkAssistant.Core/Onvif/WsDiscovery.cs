using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace FieldNetworkAssistant.Core.Onvif;

/// <summary>One answer to a WS-Discovery probe, as the device described itself.</summary>
public sealed record ProbeMatch
{
    public string EndpointReference { get; init; } = string.Empty;

    public IReadOnlyList<string> Types { get; init; } = [];

    public IReadOnlyList<string> Scopes { get; init; } = [];

    public IReadOnlyList<string> XAddrs { get; init; } = [];

    public string? RelatesTo { get; init; }
}

/// <summary>WS-Discovery 2005/04 messages as used by ONVIF. Input comes from unknown devices and is bounded.</summary>
public static class WsDiscovery
{
    public const int Port = 3702;
    public const string MulticastAddress = "239.255.255.250";
    public const int MaxMessageBytes = 64 * 1024;

    private const int MaxItems = 64;
    private const int MaxItemLength = 512;

    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Addressing = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
    private static readonly XNamespace Discovery = "http://schemas.xmlsoap.org/ws/2005/04/discovery";

    /// <summary>The two types ONVIF devices announce.</summary>
    public static readonly IReadOnlyList<(string Prefix, string Namespace, string Name)> OnvifTypes =
    [
        ("dn", "http://www.onvif.org/ver10/network/wsdl", "NetworkVideoTransmitter"),
        ("tds", "http://www.onvif.org/ver10/device/wsdl", "Device"),
    ];

    public static string BuildProbe(string messageId, (string Prefix, string Namespace, string Name) type)
    {
        var envelope = new XElement(
            Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "e", Soap.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "w", Addressing.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "d", Discovery.NamespaceName),
            new XAttribute(XNamespace.Xmlns + type.Prefix, type.Namespace),
            new XElement(
                Soap + "Header",
                new XElement(Addressing + "MessageID", messageId),
                new XElement(Addressing + "To", new XAttribute(Soap + "mustUnderstand", "true"), "urn:schemas-xmlsoap-org:ws:2005:04:discovery"),
                new XElement(Addressing + "Action", new XAttribute(Soap + "mustUnderstand", "true"), "http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe")),
            new XElement(
                Soap + "Body",
                new XElement(Discovery + "Probe", new XElement(Discovery + "Types", $"{type.Prefix}:{type.Name}"))));
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + envelope.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Returns the matches of a ProbeMatches message; empty for anything else, including broken XML.</summary>
    public static IReadOnlyList<ProbeMatch> ParseProbeMatches(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length is 0 or > MaxMessageBytes || SafeXml.Load(datagram.ToArray()) is not { Root: { } root })
        {
            return [];
        }

        // Namespaces are matched by local name: devices exist that use other WS-Discovery versions or prefixes.
        var relatesTo = Descendants(root, "RelatesTo").FirstOrDefault()?.Value.Trim();
        var matches = new List<ProbeMatch>();
        foreach (var match in Descendants(root, "ProbeMatch").Take(MaxItems))
        {
            var types = Words(match, "Types")
                .Select(t => t[(t.LastIndexOf(':') + 1)..])
                .Where(t => t.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var xaddrs = Words(match, "XAddrs")
                .Where(x => Uri.TryCreate(x, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var endpoint = Descendants(match, "Address").FirstOrDefault()?.Value.Trim() ?? string.Empty;
            if (endpoint.Length == 0 && xaddrs.Count == 0)
            {
                continue;
            }

            matches.Add(new ProbeMatch
            {
                EndpointReference = Bound(endpoint),
                Types = types,
                Scopes = Words(match, "Scopes").Distinct(StringComparer.Ordinal).ToList(),
                XAddrs = xaddrs,
                RelatesTo = relatesTo,
            });
        }

        return matches;
    }

    /// <summary>The value of an ONVIF scope such as onvif://www.onvif.org/name/Camera%2012.</summary>
    public static string? ScopeValue(IEnumerable<string> scopes, string category)
    {
        var prefix = $"onvif://www.onvif.org/{category}/";
        var values = scopes
            .Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && s.Length > prefix.Length)
            .Select(s => Printable(Uri.UnescapeDataString(s[prefix.Length..])))
            .Where(s => s.Length > 0)
            .ToList();
        return values.Count == 0 ? null : string.Join(", ", values);
    }

    public static string Printable(string text) =>
        Bound(new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim());

    private static IEnumerable<XElement> Descendants(XElement element, string localName) =>
        element.Descendants().Where(e => e.Name.LocalName == localName);

    private static IEnumerable<string> Words(XElement match, string name) =>
        (match.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value ?? string.Empty)
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length <= MaxItemLength)
            .Take(MaxItems);

    private static string Bound(string text) => text.Length <= MaxItemLength ? text : text[..MaxItemLength];
}

/// <summary>XML from the network: no DTD, no external resources, limited size.</summary>
public static class SafeXml
{
    public static XDocument? Load(byte[] content, int maxCharacters = 512 * 1024)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = maxCharacters,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        try
        {
            using var stream = new MemoryStream(content);
            using var reader = XmlReader.Create(stream, settings);
            var document = XDocument.Load(reader);
            return document;
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return null;
        }
    }
}

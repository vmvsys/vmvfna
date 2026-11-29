using System.Globalization;
using System.Text.RegularExpressions;
using FieldNetworkAssistant.Core.Inventory;
using FieldNetworkAssistant.Core.Localization;

namespace FieldNetworkAssistant.Core.Fingerprinting;

/// <summary>
/// Guesses what a device is from what was observed about it. The result is a guess with its reasons, never an
/// identification.
/// </summary>
public sealed class FingerprintEngine(FingerprintRuleSet rules)
{
    public const string Unknown = "unknown";

    /// <summary>Below this the observations are too weak to name a type.</summary>
    public const double MinimumConfidence = 0.45;

    private const double MaximumConfidence = 0.95;

    /// <summary>A second category this close to the first makes the answer doubtful.</summary>
    private const double CompetitionMargin = 0.2;

    public FingerprintRuleSet Rules => rules;

    /// <param name="gateways">Gateways of the local interfaces.</param>
    public FingerprintFacts Evaluate(DeviceRecord device, IReadOnlySet<Net.Ipv4Address>? gateways = null, DateTimeOffset? now = null)
    {
        var evidence = new List<FingerprintEvidence>();
        foreach (var rule in rules.Rules)
        {
            if (Match(rule, device, gateways) is { } observed)
            {
                evidence.Add(new(rule.Id, rule.Category, rule.Weight, observed));
            }
        }

        // Independent supporting observations add up without ever reaching certainty: 1 - (1-a)(1-b)...
        var scores = evidence
            .GroupBy(e => e.Category)
            .Select(g => (Category: g.Key, Score: Math.Min(MaximumConfidence, 1 - g.Aggregate(1.0, (rest, e) => rest * (1 - e.Weight)))))
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Category, StringComparer.Ordinal)
            .ToList();
        var determined = now ?? DateTimeOffset.Now;
        if (scores.Count == 0)
        {
            return new FingerprintFacts { Determined = determined };
        }

        var best = scores[0];
        var confidence = best.Score;
        string? competing = null;
        if (scores.Count > 1 && best.Score - scores[1].Score < CompetitionMargin)
        {
            // Conflicting evidence: the closer the second explanation, the less the first one can be trusted.
            competing = scores[1].Category;
            confidence *= 0.6 + (2 * (best.Score - scores[1].Score));
        }

        confidence = Math.Round(Math.Min(confidence, MaximumConfidence), 2);
        var known = confidence >= MinimumConfidence;
        return new FingerprintFacts
        {
            TypeId = known ? best.Category : Unknown,
            Confidence = known ? confidence : 0,
            CompetingTypeId = known ? competing : null,
            Evidence = evidence.OrderByDescending(e => e.Category == best.Category).ThenByDescending(e => e.Weight).ToList(),
            Determined = determined,
        };
    }

    public string CategoryName(string? id) =>
        id is null || rules.Category(id) is not { } category ? L.T("Unknown device")
        : L.IsRussian && category.Ru.Length > 0 ? category.Ru
        : category.En;

    public string Reason(FingerprintEvidence evidence)
    {
        var rule = rules.Rule(evidence.RuleId);
        var text = rule is null ? evidence.RuleId : L.IsRussian && rule.Ru.Length > 0 ? rule.Ru : rule.En;
        return evidence.Observed.Length == 0 ? text : $"{text}: {evidence.Observed}";
    }

    /// <summary>What satisfied the rule, or null when it does not apply.</summary>
    private static string? Match(FingerprintRule rule, DeviceRecord device, IReadOnlySet<Net.Ipv4Address>? gateways)
    {
        var observed = new List<string>();
        bool Texts(IReadOnlyList<string>? wanted, IEnumerable<string?> sources)
        {
            if (wanted is null)
            {
                return true;
            }

            foreach (var source in sources)
            {
                if (source is { Length: > 0 } && wanted.Any(w => Contains(source, w, rule.WholeWord)))
                {
                    observed.Add(source.Length <= 80 ? source : source[..80]);
                    return true;
                }
            }

            return false;
        }

        if (rule.Ports is { } ports)
        {
            var open = device.OpenPorts.Intersect(ports).ToList();
            if (open.Count == 0)
            {
                return null;
            }

            observed.Add(string.Join(", ", open.Select(p => p.ToString(CultureInfo.InvariantCulture))));
        }

        if (rule.Rtsp is { } rtsp)
        {
            var detected = device.Rtsp?.EndpointDetected == true || device.Banners.Any(b => b.Contains("RTSP/", StringComparison.Ordinal));
            if (detected != rtsp)
            {
                return null;
            }
        }

        if (rule.IsGateway is { } gateway && (gateways?.Contains(device.IpAddress) == true) != gateway)
        {
            return null;
        }

        var onvif = device.Onvif;
        if ((rule.OnvifType is not null || rule.OnvifScope is not null || rule.OnvifText is not null) && onvif is null)
        {
            return null;
        }

        return Texts(rule.Vendor, [device.Vendor])
               && Texts(rule.HostName, [device.HostName])
               && Texts(rule.HttpText, device.Http.SelectMany(h => new[] { h.Title, h.Server, h.Realm }))
               && Texts(rule.Banner, device.Banners.Concat(device.Http.Select(h => h.Server)))
               && Texts(rule.OnvifType, onvif?.Types ?? [])
               && Texts(rule.OnvifScope, onvif?.Scopes ?? [])
               && Texts(rule.OnvifText, [onvif?.Name, onvif?.Model, onvif?.Hardware])
               && Texts(rule.SnmpText, [device.Snmp?.Description, device.Snmp?.Name])
               && Texts(rule.UpnpType, device.Upnp?.DeviceTypes ?? [])
               && Texts(rule.UpnpText, [device.Upnp?.FriendlyName, device.Upnp?.ModelName, device.Upnp?.Manufacturer])
            ? string.Join("; ", observed)
            : null;
    }

    private static bool Contains(string text, string wanted, bool wholeWord) =>
        wholeWord
            ? Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{Nd}}]){Regex.Escape(wanted)}(?![\p{{L}}])", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100))
            : text.Contains(wanted, StringComparison.OrdinalIgnoreCase);
}

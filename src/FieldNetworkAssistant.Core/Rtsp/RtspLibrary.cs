using System.Globalization;
using System.Text.Json;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.Core.Rtsp;

/// <param name="Official">Published by the maker of the device. Everything else is marked as unofficial.</param>
public sealed record RtspSource(string Title, string Publisher, string Url, bool Official, string? Date = null);

public sealed record RtspStream(string Id, string Path);

public sealed record RtspProfile
{
    public required string Id { get; init; }

    /// <summary>The model family or kind of device the paths are stated for.</summary>
    public required string Family { get; init; }

    /// <summary>"camera", "recorder", "encoder".</summary>
    public IReadOnlyList<string> DeviceTypes { get; init; } = [];

    /// <summary>The number the first channel has in the path: 0 or 1. Absent when the paths have no channel.</summary>
    public int? FirstChannel { get; init; }

    public int? MaxChannel { get; init; }

    public required IReadOnlyList<RtspStream> Streams { get; init; }

    public int Port { get; init; } = RtspUrl.DefaultPort;

    /// <summary>"high", "medium" or "low".</summary>
    public string Confidence { get; init; } = "low";

    public string NotesEn { get; init; } = string.Empty;

    public string NotesRu { get; init; } = string.Empty;

    public required IReadOnlyList<RtspSource> Sources { get; init; }

    public bool HasChannels => FirstChannel is not null;

    public bool IsOfficial => Sources.Any(s => s.Official);

    public string Notes => L.IsRussian && NotesRu.Length > 0 ? NotesRu : NotesEn;

    public string Title => $"{Family}{(IsOfficial ? string.Empty : " - " + L.T("unofficial"))}";

    /// <summary>The path for a channel the user counts from 1, as printed on recorders.</summary>
    public string Path(RtspStream stream, int channel)
    {
        var number = Math.Clamp(channel, 1, MaxChannel ?? 1) - 1 + (FirstChannel ?? 1);
        return stream.Path
            .Replace("{channel2}", number.ToString("00", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{channel}", number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    public static string ConfidenceName(string value) => value switch
    {
        "high" => L.T("high"),
        "medium" => L.T("medium"),
        _ => L.T("low"),
    };

    public static string StreamName(string id) => id switch
    {
        "main" => L.T("Main stream"),
        "sub" => L.T("Sub stream"),
        "third" => L.T("Third stream"),
        _ when id.StartsWith("profile", StringComparison.Ordinal) => L.F("Profile {0}", id["profile".Length..]),
        _ when id.StartsWith("channel", StringComparison.Ordinal) => L.F("View {0}", id["channel".Length..]),
        _ when id.StartsWith("candidate", StringComparison.Ordinal) => L.F("Possible path {0}", id["candidate".Length..]),
        _ => id,
    };
}

public sealed record RtspManufacturer
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Spellings under which devices name their maker.</summary>
    public IReadOnlyList<string> Match { get; init; } = [];

    public required IReadOnlyList<RtspProfile> Profiles { get; init; }
}

/// <summary>One address to try.</summary>
public sealed record RtspCandidate(RtspManufacturer Manufacturer, RtspProfile Profile, RtspStream Stream, int Channel, string Path)
{
    public string Title => Profile.HasChannels
        ? L.F("{0}, channel {1}: {2}", RtspProfile.StreamName(Stream.Id), Channel, Path)
        : $"{RtspProfile.StreamName(Stream.Id)}: {Path}";
}

internal sealed record RtspLibraryFile(int Version, string? Verified, List<RtspManufacturer>? Manufacturers);

/// <summary>
/// Paths that cameras and recorders of a maker are documented to use, each with its source. The data is a file: it can
/// be extended or corrected without changing the program. A documented path is not a promise that a device offers it.
/// </summary>
public sealed class RtspLibrary
{
    public const int FileVersion = 1;
    public const int MaxFileBytes = 2 * 1024 * 1024;
    private const string EmbeddedName = "rtsp-paths.json";

    private static readonly Lazy<RtspLibrary> Embedded = new(() => Load(null));

    private readonly List<RtspManufacturer> _manufacturers = [];

    public static RtspLibrary BuiltIn => Embedded.Value;

    public IReadOnlyList<RtspManufacturer> Manufacturers => _manufacturers;

    /// <summary>The day the sources were last read.</summary>
    public string Verified { get; private set; } = string.Empty;

    public string? UserFileProblem { get; private set; }

    public static RtspLibrary Load(string? userFile)
    {
        var library = new RtspLibrary();
        using (var stream = typeof(RtspLibrary).Assembly.GetManifestResourceStream(EmbeddedName)
            ?? throw new InvalidOperationException("The built-in RTSP library is missing."))
        {
            library.Merge(stream);
        }

        if (userFile is not null && File.Exists(userFile))
        {
            try
            {
                using var stream = File.OpenRead(userFile);
                if (stream.Length > MaxFileBytes)
                {
                    throw new InvalidDataException("the file is too large");
                }

                library.Merge(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                library.UserFileProblem = ex.Message;
            }
        }

        return library;
    }

    /// <summary>Adds makers; profiles with a known identifier replace the earlier ones.</summary>
    public void Merge(Stream json)
    {
        var file = JsonSerializer.Deserialize<RtspLibraryFile>(json, JsonDefaults.Options);
        if (file is null || file.Version != FileVersion)
        {
            throw new InvalidDataException($"expected \"version\": {FileVersion}");
        }

        foreach (var maker in file.Manufacturers ?? [])
        {
            if (maker is null || string.IsNullOrWhiteSpace(maker.Id) || string.IsNullOrWhiteSpace(maker.Name) || maker.Profiles is null)
            {
                throw new InvalidDataException($"a manufacturer needs an id, a name and profiles: {maker?.Id}");
            }

            foreach (var profile in maker.Profiles)
            {
                if (Problem(profile) is { } problem)
                {
                    throw new InvalidDataException($"{maker.Id}/{profile?.Id}: {problem}");
                }
            }
        }

        foreach (var maker in file.Manufacturers ?? [])
        {
            var index = _manufacturers.FindIndex(m => m.Id == maker.Id);
            if (index < 0)
            {
                _manufacturers.Add(maker);
                continue;
            }

            var known = _manufacturers[index];
            var profiles = known.Profiles.Where(p => maker.Profiles.All(n => n.Id != p.Id)).Concat(maker.Profiles).ToList();
            _manufacturers[index] = known with { Name = maker.Name, Match = [.. known.Match.Union(maker.Match)], Profiles = profiles };
        }

        Verified = file.Verified ?? Verified;
    }

    private static string? Problem(RtspProfile? profile)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Family))
        {
            return "a profile needs an id and a family";
        }

        if (profile.Streams is not { Count: > 0 and <= 32 } || profile.Sources is not { Count: > 0 })
        {
            return "a profile needs paths and at least one source";
        }

        // A path is only a path: it must not redirect the request to another host or carry control characters.
        return profile.Streams.Any(s => string.IsNullOrWhiteSpace(s.Id) || s.Path is not { Length: > 0 and <= 512 } || s.Path[0] != '/'
                || s.Path.Any(c => char.IsControl(c) || c is ' ' or '@')) ? "a path starts with \"/\" and has no spaces or \"@\""
            : profile.Port is < 1 or > 65535 || profile.FirstChannel is < 0 or > 1 || (profile.FirstChannel is not null && profile.MaxChannel is not (> 0 and <= 1024))
                ? "the port or the channel numbers are out of range"
            : null;
    }

    /// <summary>The maker a device names itself after, if the library knows it.</summary>
    public RtspManufacturer? Find(params string?[] names)
    {
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            var found = _manufacturers.FirstOrDefault(m => m.Match.Append(m.Name).Any(match => ContainsWord(name!, match)));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static bool ContainsWord(string text, string word)
    {
        for (var at = text.IndexOf(word, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(word, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var before = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
            var after = at + word.Length == text.Length || !char.IsLetterOrDigit(text[at + word.Length]);
            if (before && after)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The addresses of a maker for one channel: documented ones first, the doubtful ones last.</summary>
    public static IReadOnlyList<RtspCandidate> Candidates(RtspManufacturer manufacturer, int channel = 1, RtspProfile? profile = null)
    {
        static int Rank(RtspProfile p) => (p.IsOfficial ? 0 : 10) + (p.Confidence switch { "high" => 0, "medium" => 1, _ => 2 });

        return [.. (profile is null ? manufacturer.Profiles.OrderBy(Rank).ToList() : [profile])
            .SelectMany(p => p.Streams.Select(s => new RtspCandidate(manufacturer, p, s, p.HasChannels ? Math.Clamp(channel, 1, p.MaxChannel!.Value) : 1, p.Path(s, channel))))
            .DistinctBy(c => (c.Profile.Port, c.Path))];
    }
}

using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Vendors;

/// <summary>
/// Holds the vendor database. The snapshot built into the application is used unless the user has updated or imported
/// a newer one; without any database the application keeps working and shows MAC addresses only.
/// </summary>
public sealed class VendorService
{
    private const string EmbeddedName = "oui.tsv.gz";
    private const int MinimumLargeRegistryEntries = 10000;

    private static readonly string[] Sources =
    [
        "https://standards-oui.ieee.org/oui/oui.csv",
        "https://standards-oui.ieee.org/oui28/mam.csv",
        "https://standards-oui.ieee.org/oui36/oui36.csv",
        "https://standards-oui.ieee.org/iab/iab.csv",
    ];

    private readonly string _userPath;
    private readonly IAppLog _log;
    private volatile VendorDatabase _database = VendorDatabase.Empty;

    public VendorService(string userDatabasePath, IAppLog? log = null)
    {
        _userPath = userDatabasePath;
        _log = log ?? NullLog.Instance;
        Reload();
    }

    public VendorDatabase Database => _database;

    public string Origin { get; private set; } = "none";

    public VendorLookup Lookup(MacAddress mac) => _database.Lookup(mac);

    public string Describe(MacAddress mac) => _database.Lookup(mac).Display;

    public void Reload()
    {
        if (File.Exists(_userPath))
        {
            try
            {
                using var file = File.OpenRead(_userPath);
                var user = VendorDatabase.LoadCompressed(file);
                if (user.Count > 0)
                {
                    _database = user;
                    Origin = "updated by user";
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _log.Error("The user vendor database could not be read; using the built-in one", ex);
            }
        }

        using var embedded = typeof(VendorService).Assembly.GetManifestResourceStream(EmbeddedName);
        if (embedded is null)
        {
            _database = VendorDatabase.Empty;
            Origin = "none";
            return;
        }

        _database = VendorDatabase.LoadCompressed(embedded);
        Origin = "built in";
    }

    /// <summary>Replaces the database with the current IEEE registry. Only runs when the user asks for it.</summary>
    public async Task<int> UpdateFromIeeeAsync(HttpClient client, CancellationToken cancellationToken = default)
    {
        var entries = new List<VendorEntry>();
        foreach (var url in Sources)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"{BuildInfo.ProductName}/{BuildInfo.Version}");
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            entries.AddRange(VendorDatabase.ParseIeeeCsv(new StringReader(text)));
        }

        if (entries.Count(e => e.Bits == 24) < MinimumLargeRegistryEntries)
        {
            throw new InvalidDataException(L.T("The downloaded registry is incomplete; the existing database was kept."));
        }

        Replace(VendorDatabase.FromEntries(entries, DateTime.UtcNow.ToString("yyyy-MM-dd")));
        return _database.Count;
    }

    /// <summary>
    /// Imports IEEE CSV files copied to the laptop (offline update). Imported entries are merged over the current data.
    /// </summary>
    public int Import(IEnumerable<string> csvPaths)
    {
        var imported = new List<VendorEntry>();
        foreach (var path in csvPaths)
        {
            using var reader = new StreamReader(path);
            imported.AddRange(VendorDatabase.ParseIeeeCsv(reader));
        }

        if (imported.Count == 0)
        {
            throw new InvalidDataException(L.T("No MAC assignments were found in the selected files."));
        }

        Replace(VendorDatabase.FromEntries(
            _database.Entries().Concat(imported),
            DateTime.UtcNow.ToString("yyyy-MM-dd")));
        return imported.Count;
    }

    /// <summary>Returns to the built-in database.</summary>
    public void RemoveUserDatabase()
    {
        File.Delete(_userPath);
        Reload();
    }

    private void Replace(VendorDatabase database)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_userPath))!);
        var temp = _userPath + ".tmp";
        using (var file = File.Create(temp))
        {
            database.SaveCompressed(file);
        }

        File.Move(temp, _userPath, overwrite: true);
        _database = database;
        Origin = "updated by user";
        _log.Info("Vendor database replaced", ("entries", database.Count));
    }
}

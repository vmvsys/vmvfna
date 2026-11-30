using System.ComponentModel;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Security;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Sites;

/// <summary>
/// The SNMP profiles of the active site. Names and settings are part of the site; secrets are in the protected storage
/// of the operating system under a key of this site, so that another site, a copy or an imported file never gets them.
/// </summary>
public sealed class SnmpProfiles(SiteManager sites, ICredentialStore store)
{
    public const int MaxProfiles = 100;

    /// <summary>Secrets the user did not want stored; gone when the program ends.</summary>
    private readonly Dictionary<string, SnmpCredential> _session = [];

    public bool CanStoreSecrets => store.IsAvailable;

    public IReadOnlyList<SnmpProfile> All => sites.Active.Settings.SnmpProfiles;

    public SnmpProfile? Find(string? id) => All.FirstOrDefault(p => p.Id == id);

    private string Key(string profileId) => $"snmp-profile:{sites.Active.Id}:{profileId}";

    /// <summary>Adds or replaces a profile.</summary>
    /// <param name="secret">The secrets typed by the user; null keeps what is stored.</param>
    /// <param name="keep">Store the secrets in Windows; otherwise they are held until the program ends.</param>
    /// <returns>A message when the profile could not be saved.</returns>
    public string? Save(SnmpProfile profile, SnmpCredential? secret, bool keep = true)
    {
        profile = profile.Normalize();
        if (profile.Name.Length == 0)
        {
            return L.T("Enter a name for the profile.");
        }

        var others = All.Where(p => p.Id != profile.Id).ToList();
        if (others.Any(p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return L.T("A profile with this name already exists.");
        }

        if (others.Count >= MaxProfiles)
        {
            return L.T("There are too many profiles.");
        }

        if (secret is not null)
        {
            if (secret.Problem() is { } problem)
            {
                return problem;
            }

            if (keep)
            {
                if (!store.IsAvailable || !store.Save(Key(profile.Id), SnmpSecrets.Encode(secret)))
                {
                    return L.T("The password could not be stored by Windows.");
                }

                _session.Remove(Key(profile.Id));
            }
            else
            {
                try
                {
                    store.Delete(Key(profile.Id));
                }
                catch (Win32Exception ex)
                {
                    return L.F("The stored password could not be removed: {0}", ex.Message);
                }

                _session[Key(profile.Id)] = secret;
            }
        }

        var list = All.ToList();
        var index = list.FindIndex(p => p.Id == profile.Id);
        if (index < 0)
        {
            list.Add(profile);
        }
        else
        {
            list[index] = profile;
        }

        return sites.SaveSnmpProfiles(list);
    }

    /// <summary>What to send for a profile; null when its secrets are not stored on this computer.</summary>
    public SnmpCredential? Credential(SnmpProfile profile)
    {
        var secret = _session.GetValueOrDefault(Key(profile.Id)) ?? (store.Read(Key(profile.Id)) is { } saved ? SnmpSecrets.Decode(saved) : null);
        if (secret is null || (profile.Version == SnmpVersion.V3) != (secret.Version == SnmpVersion.V3))
        {
            return null;
        }

        var credential = profile.Version != SnmpVersion.V3
            ? new SnmpCredential { Version = profile.Version, Community = secret.Community }
            : new SnmpCredential
            {
                Version = SnmpVersion.V3,
                UserName = profile.UserName,
                Auth = profile.Auth,
                AuthPassword = profile.Auth == SnmpAuthProtocol.None ? string.Empty : secret.AuthPassword,
                Priv = profile.Priv,
                PrivPassword = profile.Priv == SnmpPrivProtocol.None ? string.Empty : secret.PrivPassword,
                ContextName = profile.ContextName,
            };
        return credential.Problem() is null ? credential : null;
    }

    /// <summary>Whether the secrets of a profile are kept in Windows, rather than only until the program ends.</summary>
    public bool IsStored(SnmpProfile profile) => !_session.ContainsKey(Key(profile.Id)) && store.Read(Key(profile.Id)) is not null;

    /// <summary>Removes a profile together with its secrets.</summary>
    public string? Remove(string id)
    {
        try
        {
            store.Delete(Key(id));
            _session.Remove(Key(id));
        }
        catch (Win32Exception ex)
        {
            return L.F("The stored password could not be removed: {0}", ex.Message);
        }

        return sites.SaveSnmpProfiles([.. All.Where(p => p.Id != id)]);
    }

    /// <summary>
    /// Gives a profile saved under a new identifier the secrets it had before (the guest profile, or the original of a
    /// copy made with "save as").
    /// </summary>
    public string? CopySecrets(string fromSiteId, string toSiteId)
    {
        foreach (var profile in sites.Find(toSiteId)?.Settings.SnmpProfiles ?? [])
        {
            var from = $"snmp-profile:{fromSiteId}:{profile.Id}";
            var to = $"snmp-profile:{toSiteId}:{profile.Id}";
            if (_session.TryGetValue(from, out var held))
            {
                _session[to] = held;
            }
            else if (store.Read(from) is { } saved && !store.Save(to, saved))
            {
                return L.T("The password could not be stored by Windows.");
            }
        }

        return null;
    }

    /// <summary>Removes the secrets of a site that is about to be deleted.</summary>
    public string? ForgetSite(string siteId)
    {
        try
        {
            foreach (var profile in sites.Find(siteId)?.Settings.SnmpProfiles ?? [])
            {
                store.Delete($"snmp-profile:{siteId}:{profile.Id}");
                _session.Remove($"snmp-profile:{siteId}:{profile.Id}");
            }

            return null;
        }
        catch (Win32Exception ex)
        {
            return L.F("The stored password could not be removed: {0}", ex.Message);
        }
    }
}

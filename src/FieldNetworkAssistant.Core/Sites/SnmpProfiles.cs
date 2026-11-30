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

    public bool CanStoreSecrets => store.IsAvailable;

    public IReadOnlyList<SnmpProfile> All => sites.Active.Settings.SnmpProfiles;

    public SnmpProfile? Find(string? id) => All.FirstOrDefault(p => p.Id == id);

    private string Key(string profileId) => $"snmp-profile:{sites.Active.Id}:{profileId}";

    /// <summary>Adds or replaces a profile.</summary>
    /// <param name="secret">The secrets typed by the user; null keeps what is stored.</param>
    /// <returns>A message when the profile could not be saved.</returns>
    public string? Save(SnmpProfile profile, SnmpCredential? secret)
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

            if (!store.IsAvailable || !store.Save(Key(profile.Id), SnmpSecrets.Encode(secret)))
            {
                return L.T("The password could not be stored by Windows.");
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
        if (store.Read(Key(profile.Id)) is not { } saved || SnmpSecrets.Decode(saved) is not { } secret
            || (profile.Version == SnmpVersion.V3) != (secret.Version == SnmpVersion.V3))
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

    /// <summary>Removes a profile together with its secrets.</summary>
    public string? Remove(string id)
    {
        try
        {
            store.Delete(Key(id));
        }
        catch (Win32Exception ex)
        {
            return L.F("The stored password could not be removed: {0}", ex.Message);
        }

        return sites.SaveSnmpProfiles([.. All.Where(p => p.Id != id)]);
    }

    /// <summary>Removes the secrets of a site that is about to be deleted.</summary>
    public string? ForgetSite(string siteId)
    {
        try
        {
            foreach (var profile in sites.Find(siteId)?.Settings.SnmpProfiles ?? [])
            {
                store.Delete($"snmp-profile:{siteId}:{profile.Id}");
            }

            return null;
        }
        catch (Win32Exception ex)
        {
            return L.F("The stored password could not be removed: {0}", ex.Message);
        }
    }
}

using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Persistence;

namespace FieldNetworkAssistant.Windows.Elevation;

/// <summary>
/// The ownership registry decides which addresses the elevated process may delete, so ordinary users may read it but
/// only administrators may change it.
/// </summary>
public static class SecureStorage
{
    public static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), BuildInfo.ProductName);

    public static string RegistryPath => Path.Combine(Directory, "owned-addresses.json");

    public static string HelperLogPath => Path.Combine(Directory, "helper.log");

    private static SecurityIdentifier Administrators => new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static SecurityIdentifier LocalSystem => new(WellKnownSidType.LocalSystemSid, null);

    /// <summary>Creates or repairs the protected directory. Requires administrator rights.</summary>
    public static void EnsureProtected() => EnsureProtected(Directory);

    public static void EnsureProtected(string path)
    {
        var info = new DirectoryInfo(path);
        if (info.Exists)
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new UnauthorizedAccessException(L.F("'{0}' is a link; remove it and try again.", path));
            }

            // Any user can create folders in ProgramData. One that somebody else created is not trusted, nor its files.
            var owner = (SecurityIdentifier?)info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            if (owner is null || (owner != Administrators && owner != LocalSystem))
            {
                info.Delete(recursive: true);
                info.Refresh();
            }
        }

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags Inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new(Administrators, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(LocalSystem, FileSystemRights.FullControl, Inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute,
            Inherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.SetOwner(Administrators);

        if (info.Exists)
        {
            info.SetAccessControl(security);
        }
        else
        {
            info.Create(security);
        }
    }
}

/// <summary>Read-only access to the registry for the unelevated user interface.</summary>
public static class OwnedRegistryReader
{
    public static IReadOnlyList<OwnedAddress> Read(string path, IAppLog log)
    {
        try
        {
            if (!File.Exists(path))
            {
                return [];
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<OwnedAddressDocument>(stream, JsonDefaults.Options)?.Addresses ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Error("The ownership registry could not be read", ex, ("path", path));
            return [];
        }
    }
}

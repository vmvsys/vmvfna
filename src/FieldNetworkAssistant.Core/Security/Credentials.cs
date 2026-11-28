namespace FieldNetworkAssistant.Core.Security;

/// <summary>A user name and password typed by the user. Its text form never includes the password.</summary>
public sealed class DeviceCredential(string userName, string password)
{
    public string UserName { get; } = userName;

    public string Password { get; } = password;

    public override string ToString() => $"credential for '{UserName}'";
}

/// <summary>Keeps credentials the user asked to remember, encrypted by the operating system.</summary>
public interface ICredentialStore
{
    /// <summary>False when there is no protected storage; nothing is then remembered.</summary>
    bool IsAvailable { get; }

    DeviceCredential? Read(string key);

    /// <summary>Returns false when the credential could not be stored.</summary>
    bool Save(string key, DeviceCredential credential);

    void Delete(string key);
}

public sealed class NoCredentialStore : ICredentialStore
{
    public static readonly NoCredentialStore Instance = new();

    public bool IsAvailable => false;

    public DeviceCredential? Read(string key) => null;

    public bool Save(string key, DeviceCredential credential) => false;

    public void Delete(string key)
    {
    }
}

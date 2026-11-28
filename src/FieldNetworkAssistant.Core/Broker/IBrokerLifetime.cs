namespace FieldNetworkAssistant.Core.Broker;

/// <summary>User choices the component making the changes needs to know.</summary>
public sealed record BrokerSettings(bool CleanupOnExit = true, bool AllowVirtualAdapters = false, bool Russian = false);

/// <summary>Implemented by brokers that hold an elevated process or their own policy.</summary>
public interface IBrokerLifetime
{
    /// <summary>What happens to added addresses on exit, which adapter types may be changed, and the message language.</summary>
    Task ConfigureAsync(BrokerSettings settings);

    /// <summary>Releases the elevated process, removing added addresses first when requested.</summary>
    Task<BrokerResult> ShutdownAsync(bool removeAddresses);
}

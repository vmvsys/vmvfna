namespace FieldNetworkAssistant.Core.Broker;

/// <summary>Implemented by brokers that hold an elevated process.</summary>
public interface IBrokerLifetime
{
    /// <summary>What should happen to added addresses if the application ends unexpectedly or exits.</summary>
    Task SetCleanupOnExitAsync(bool value);

    /// <summary>Releases the elevated process, removing added addresses first when requested.</summary>
    Task<BrokerResult> ShutdownAsync(bool removeAddresses);
}

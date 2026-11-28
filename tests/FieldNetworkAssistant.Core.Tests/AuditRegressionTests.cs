using FieldNetworkAssistant.Core.Broker;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Net;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>Defects found by the audit of the first version.</summary>
public class AuditRegressionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_locked_settings_file_is_not_treated_as_damaged_and_is_not_overwritten()
    {
        // An unreadable file is simulated by a directory of the same name on systems without mandatory file locks.
        Assert.SkipUnless(OperatingSystem.IsWindows() || Environment.UserName != "root", "needs file permissions");
        using var dir = new TempDirectory();
        var path = dir.File("settings.json");
        new SettingsService(path).Update(s => s.DhcpWaitSeconds = 33);

        using (Lock(path))
        {
            File.Delete(path + ".bak");
            var service = new SettingsService(path);
            Assert.NotNull(service.LoadWarning);
            Assert.NotNull(service.Update(s => s.DhcpWaitSeconds = 55));
        }

        Assert.Empty(Directory.GetFiles(dir.Path, "settings.json.corrupt-*"));
        Assert.Equal(33, new SettingsService(path).Current.DhcpWaitSeconds);
    }

    [Fact]
    public async Task The_record_of_an_address_survives_an_adapter_missing_from_one_reading()
    {
        var network = FakeNetwork.WithDhcpLan();
        var store = new MemoryOwnedStore();
        var broker = new AddressBroker(network, network, store, options: new AddressBrokerOptions { PollInterval = TimeSpan.FromMilliseconds(5) });
        var address = Ipv4Address.Parse("172.16.10.249");
        Assert.True((await broker.AddAsync(FakeNetwork.EthId, address, 24, TimeSpan.FromSeconds(2), Ct)).IsSuccess);

        var adapter = network.Eth;
        network.RemoveAdapter(FakeNetwork.EthId);
        Assert.True((await broker.RemoveAllAsync(Ct)).IsSuccess);
        network.Put(adapter);

        Assert.True((await broker.RemoveAllAsync(Ct)).IsSuccess);
        Assert.DoesNotContain(network.Eth.Addresses, a => a.Address == address);
        Assert.Empty(store.Load());
    }

    private static IDisposable Lock(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        }

        File.SetUnixFileMode(path, UnixFileMode.None);
        return new Restore(path);
    }

    private sealed class Restore(string path) : IDisposable
    {
        public void Dispose()
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }
}

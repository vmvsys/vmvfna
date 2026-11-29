using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Tests;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.App.Tests;

public class IpSettingsUiTests
{
    private static CheckBox Switch(Harness h) => h.Find<CheckBox>(c => c.Name == "DhcpSwitch");

    private static async Task ClickAsync(Harness h)
    {
        var box = Switch(h);

        // As a mouse click does: the box changes, then its command runs.
        box.IsChecked = !box.IsChecked;
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)box.Command!).ExecuteAsync(null);
        await Harness.SettleAsync();
    }

    [AvaloniaFact]
    public async Task Switching_DHCP_off_asks_for_settings_and_confirmation_and_back_again()
    {
        await using var h = await new Harness().ShowAsync();
        var page = h.Vm.Network;
        h.Vm.CurrentPage = page;
        await Harness.SettleAsync(300);
        Assert.True(Switch(h).IsChecked);
        Assert.True(Switch(h).IsEffectivelyEnabled);
        Assert.False(page.CanEditStatic);

        // Unchecking only opens the form, filled with what DHCP gave.
        await ClickAsync(h);
        Assert.True(page.IsEditingIp);
        Assert.False(Switch(h).IsChecked);
        Assert.Equal(("192.168.1.50", "255.255.255.0", "192.168.1.1"), (page.StaticAddress, page.StaticMask, page.StaticGateway));
        Assert.Empty(h.Configurator.Applied);
        await h.ScreenshotAsync("1-network-static");

        // Checking again closes the form and changes nothing.
        await ClickAsync(h);
        Assert.False(page.IsEditingIp);
        Assert.True(Switch(h).IsChecked);
        Assert.Empty(h.Configurator.Applied);
        Assert.Empty(h.Ui.Confirmations);

        await ClickAsync(h);
        page.StaticAddress = "192.168.1.200";
        page.StaticMask = "/33";
        await page.ApplyStaticCommand.ExecuteAsync(null);
        Assert.True(page.IsError);
        page.StaticMask = "24";
        page.StaticGateway = "10.0.0.1";
        await page.ApplyStaticCommand.ExecuteAsync(null);
        Assert.True(page.IsError);
        Assert.Empty(h.Ui.Confirmations);

        // A refusal in the confirmation changes nothing.
        page.StaticGateway = "192.168.1.1";
        page.StaticDns1 = "192.168.1.1";
        page.StaticDns2 = "1.1.1.1";
        h.Ui.Answer = false;
        await page.ApplyStaticCommand.ExecuteAsync(null);
        Assert.Empty(h.Configurator.Applied);
        var asked = Assert.Single(h.Ui.Messages);
        Assert.Contains("192.168.1.200/24", asked);
        Assert.Contains("DHCP will be switched off", asked);

        h.Ui.Answer = true;
        await page.ApplyStaticCommand.ExecuteAsync(null);
        await Harness.SettleAsync(300);
        Assert.False(page.IsError, page.Message);
        Assert.False(page.IsEditingIp);
        var applied = Assert.Single(h.Configurator.Applied).Configuration;
        Assert.Equal((false, A("192.168.1.200"), 24), (applied.Dhcp, applied.Address, applied.PrefixLength));
        Assert.Equal([A("192.168.1.1"), A("1.1.1.1")], applied.DnsServers);
        Assert.False(Switch(h).IsChecked);
        Assert.True(page.CanEditStatic);
        Assert.Equal("Disabled (static)", page.DhcpStatus);

        // Back to DHCP, asked first.
        h.Ui.Answer = false;
        await ClickAsync(h);
        Assert.False(Switch(h).IsChecked);
        Assert.Single(h.Configurator.Applied);
        h.Ui.Answer = true;
        await ClickAsync(h);
        await Harness.SettleAsync(300);
        Assert.True(h.Configurator.Applied.Last().Configuration.Dhcp);
        Assert.True(Switch(h).IsChecked);
        Assert.Contains("192.168.1.200", h.Ui.Messages.Last());

        // The form offers the settings typed before.
        h.Network.Put(h.Network.Eth with { Addresses = [] });
        await page.RefreshAsync();

        // A refresh gives way to a newer one, so wait for the result rather than for this call.
        await Harness.Until(() => page.Snapshot.FindAdapter(h.Network.Eth.Id)!.Addresses.Count == 0);
        await ClickAsync(h);
        Assert.Equal(("192.168.1.200", "255.255.255.0"), (page.StaticAddress, page.StaticMask));
    }

    [AvaloniaFact]
    public async Task A_running_configuration_is_stopped_first_and_VPN_adapters_are_left_alone()
    {
        await using var h = await new Harness().ShowAsync();
        var page = h.Vm.Network;
        h.Vm.CurrentPage = page;
        await page.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => page.Profiles.Count(p => p.IsActive) == 2);
        await Harness.SettleAsync(300);

        await ClickAsync(h);
        await page.ApplyStaticCommand.ExecuteAsync(null);
        await Harness.SettleAsync(300);

        Assert.Contains("stopped first", h.Ui.Messages.Last());
        Assert.False(page.IsRunning);
        Assert.Equal(2, h.Network.Deleted.Count);
        Assert.False(h.Network.Eth.DhcpEnabled);

        h.Network.Put(FakeNetwork.Vpn(FakeNetwork.Address("10.8.0.2/24", AddressOrigin.Manual)));
        page.ShowAllAdapters = true;
        await page.RefreshAsync();
        page.SelectedAdapter = page.Adapters.Single(a => a.Id == FakeNetwork.VpnId);
        await Harness.SettleAsync(400);
        Assert.False(Switch(h).IsEffectivelyEnabled);
        Assert.False(page.CanEditStatic);
    }
}

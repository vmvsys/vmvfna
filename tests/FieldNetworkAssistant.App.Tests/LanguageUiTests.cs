using FieldNetworkAssistant.Core.Net;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using FieldNetworkAssistant.App.Diagnostics;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.Core.Configuration;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Scanning;
using FieldNetworkAssistant.Core.Tests;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.App.Tests;

public class LanguageSelectionTests
{
    private static async Task ChooseAsync(Harness h, UiLanguage language)
    {
        h.Vm.Settings.SelectedLanguage = h.Vm.Settings.Languages.Single(l => l.Value == language);
        await Harness.SettleAsync(300);
    }

    [AvaloniaTheory]
    [InlineData(true, "Сетевые интерфейсы", "Запустить")]
    [InlineData(false, "Network interfaces", "Start")]
    public async Task Follows_the_Windows_language_by_default(bool russian, string title, string button)
    {
        await using var h = await new Harness(systemRussian: russian).ShowAsync();

        Assert.Equal(UiLanguage.System, h.Services.Settings.Current.Language);
        Assert.Equal(title, h.Vm.Network.Title);
        h.Vm.CurrentPage = h.Vm.Network;
        await Harness.SettleAsync();
        Assert.NotNull(h.Find<Button>(b => b.Content as string == button));
        Assert.Equal(russian ? "Подключено" : "Connected", h.Vm.Network.ConnectionStatus);
    }

    [AvaloniaFact]
    public async Task Switching_in_settings_applies_everywhere_without_restart()
    {
        await using var h = await new Harness().ShowAsync();
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        await h.Vm.Scanner.StartCommand.ExecuteAsync(null);
        h.Vm.Scanner.SelectCommand.Execute(h.Vm.Scanner.Tiles.Single(t => t.Label == "1"));
        var details = h.Vm.Scanner.Details!;
        details.Notes = "unsaved note";
        await h.Vm.Network.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Vm.Network.Profiles.Any(p => p.IsActive));
        h.Vm.CurrentPage = h.Vm.Network;
        await Harness.SettleAsync();
        h.Vm.Monitor.AddTarget(A("192.168.1.1"), "gw");
        foreach (var page in h.Vm.Pages)
        {
            h.Vm.CurrentPage = page;
            await Harness.SettleAsync(200);
        }

        h.Vm.Traceroute.Target = "10.9.9.9";
        await h.Vm.Traceroute.StartCommand.ExecuteAsync(null);
        h.Vm.CurrentPage = h.Vm.Settings;
        await Harness.SettleAsync();

        await ChooseAsync(h, UiLanguage.Russian);
        await Harness.Until(() => h.Vm.Network.Profiles.Any(p => p.Status.StartsWith("Активен")));

        Assert.Equal(
            ["Профили объектов", "Обзор", "Сетевые интерфейсы", "Инспектор DHCP", "Сканер сети", "Трассировка", "Таблица маршрутов", "Поиск ONVIF", "Поиск UPnP", "Проверка RTSP", "SNMP", "Инфраструктура", "Захват пакетов", "Устройства", "Топология", "Мониторинг", "Отчёты", "Настройки", "О программе"],
            h.Vm.Pages.Select(p => p.Title));
        Assert.StartsWith("Готово за", h.Vm.Scanner.ProgressText);
        Assert.StartsWith("Ответ на ping:", h.Vm.Scanner.RespondedText);
        Assert.Equal("Отвечает на ping", details.StateText);
        Assert.Equal("unsaved note", details.Notes);
        Assert.Equal("Маршрутизатор", details.Categories.Single(c => c.Value == Core.Inventory.DeviceCategory.Router).Name);
        Assert.Equal("Быстрый (один ping на адрес)", h.Vm.Scanner.SelectedMode.Name);
        Assert.Equal("ICMP ping", h.Vm.Monitor.SelectedMethod.Name);
        Assert.Equal("Мониторинг выключен.", h.Vm.Monitor.StatusText);
        Assert.Equal("Роутеры и камеры (завод.)", h.Vm.Network.Profiles[0].Description);
        Assert.StartsWith("Интерфейс:", h.Vm.InterfaceSummary);
        Assert.Contains("Устройств:", h.Vm.DeviceSummary);
        Assert.NotNull(h.Find<Button>(b => b.Content as string == "Сохранить настройки"));
        Assert.Equal(UiLanguage.Russian, new SettingsService(h.Directory.File("settings.json")).Current.Language);

        // Nothing keeps a text of the previous language, on any page.
        var english = new List<string>();
        foreach (var page in h.Vm.Pages)
        {
            h.Vm.CurrentPage = page;
            await Harness.SettleAsync(300);
            english.AddRange(h.Window.GetVisualDescendants().OfType<TextBlock>()
                .Where(b => b.IsEffectivelyVisible && b.Text is { } text && !LayoutTests.IsData(text) && LayoutTests.EnglishPhrase.IsMatch(text))
                .Select(b => $"{page.Title}: {b.Text}"));
        }

        Assert.True(english.Count == 0, "Left in English after switching:\n" + string.Join('\n', english.Distinct()));
        h.Vm.CurrentPage = h.Vm.Settings;
        await Harness.SettleAsync();

        await ChooseAsync(h, UiLanguage.English);
        Assert.Equal("Network interfaces", h.Vm.Network.Title);
        Assert.NotNull(h.Find<Button>(b => b.Content as string == "Save settings"));
        Assert.Equal("Responded to ping", details.StateText);
    }

    [AvaloniaFact]
    public async Task The_manual_choice_wins_over_the_Windows_language_and_survives_a_restart()
    {
        using var directory = new TempDirectory();
        await using (var first = await new Harness(directory, systemRussian: true).ShowAsync())
        {
            await ChooseAsync(first, UiLanguage.English);
            Assert.Equal("Network interfaces", first.Vm.Network.Title);
        }

        await using var second = await new Harness(directory, systemRussian: true).ShowAsync();
        Assert.Equal("Network interfaces", second.Vm.Network.Title);
        await ChooseAsync(second, UiLanguage.System);
        Assert.Equal("Сетевые интерфейсы", second.Vm.Network.Title);
    }
}

public class LayoutTests
{
    internal static readonly Regex EnglishPhrase = new(@"\b[A-Za-z]{3,} [a-z]{2,}\b");

    /// <summary>Values that come from the adapter, the vendor registry or the test itself.</summary>
    internal static bool IsData(string text) =>
        text.StartsWith('[') || text.StartsWith("VMVFNA ", StringComparison.Ordinal) || text.Contains("Test ", StringComparison.Ordinal) || text.Contains("Co., Ltd", StringComparison.Ordinal) || text.Contains("CO.,LTD", StringComparison.Ordinal)
        || text.Contains("Systems", StringComparison.Ordinal) || text.Contains("Technology", StringComparison.Ordinal) || text.Contains("Inc", StringComparison.Ordinal)
        // Vendor column values are shortened by the table, like any vendor name.
        || text.StartsWith("Unknown (locally", StringComparison.Ordinal) || text.StartsWith("Неизвестен (локально", StringComparison.Ordinal)
        // Addresses without spaces are broken anywhere by wrapping; the star is drawn by a fallback font the measure does not use.
        || text.Contains("://", StringComparison.Ordinal) || text.StartsWith('★')
        // Names the simulated devices report about themselves, and a term that is the same in Russian.
        || text is "Gate camera" or "ICMP ping" || text.StartsWith("Lab ", StringComparison.Ordinal)
        // Network names and the names of Wi-Fi standards.
        || text.StartsWith("Neighbour", StringComparison.Ordinal) || text.StartsWith("Example Networks", StringComparison.Ordinal) || text.StartsWith("Guest network", StringComparison.Ordinal)
        || text.StartsWith("Workshop router", StringComparison.Ordinal) || text.StartsWith("workshop pass", StringComparison.Ordinal)
        // What the simulated switch reports about itself and its neighbours.
        || text is "Entrance camera" or "Floor 2 cameras" || text.Contains("sw-core", StringComparison.Ordinal) || text.Contains("sw-access", StringComparison.Ordinal)
        || text.Contains("phone-reception", StringComparison.Ordinal) || text.Contains("sw-lab", StringComparison.Ordinal) || text.StartsWith("cisco ", StringComparison.Ordinal)
        || text.Contains("GigabitEthernet", StringComparison.Ordinal) || text.Contains("description", StringComparison.Ordinal) && text.Contains("1/0/", StringComparison.Ordinal)
        // The product name, and the licences of the components, which are named as their authors name them.
        || text.StartsWith("Field Network Assistant", StringComparison.Ordinal) || text.Contains("SIL Open Font License", StringComparison.Ordinal)
        // An example of the filter language of libpcap.
        || text == "tcp port 554 and host 192.168.1.20";

    private static async Task<Harness> PopulatedAsync(bool russian, double width, double height, System.Net.IPEndPoint discovery, int cameraPort, System.Net.IPEndPoint ssdp, int agentPort, int switchPort)
    {
        var h = new Harness(systemRussian: russian, discovery: discovery, ssdp: ssdp);
        h.Network.Put(FakeNetwork.Wifi(FakeNetwork.Dhcp("192.168.1.60/24")) with { Gateways = [A("192.168.1.1")] });
        h.Window.Width = width;
        h.Window.Height = height;
        await h.ShowAsync();
        await h.Vm.Network.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Vm.Network.Profiles.Any(p => p.IsActive));
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        h.Vm.Scanner.SelectedPortProfile = h.Vm.Scanner.PortProfiles.First(p => p.Id == PortProfile.CustomId);
        await h.Vm.Scanner.StartCommand.ExecuteAsync(null);
        h.Vm.Scanner.SelectCommand.Execute(h.Vm.Scanner.Tiles.Single(t => t.Label == "1"));
        h.Vm.Scanner.Details!.ToggleFavoriteCommand.Execute(null);
        h.Vm.Devices.SelectedRow = h.Vm.Devices.Rows[0];
        h.Vm.Monitor.AddTarget(A("192.168.1.1"), "GW");
        h.Vm.Monitor.SelectedMethod = h.Vm.Monitor.Methods[1];
        h.Vm.Monitor.NewAddress = "192.168.1.200";
        h.Vm.Monitor.AddNewCommand.Execute(null);
        h.Vm.Monitor.StartCommand.Execute(null);
        await Harness.Until(() => h.Vm.Monitor.Rows.All(r => r.Stats.Sent >= 1));
        await h.Vm.Monitor.StopCommand.ExecuteAsync(null);

        // The longest values the table can show after a week of checks every second.
        var rows = h.Vm.Monitor.Rows;
        rows[0].Update(rows[0].Stats with { Sent = 604800, Received = 604800, TotalMs = 604800L * 4000, CurrentMs = 4000 });
        rows[1].Update(rows[1].Stats with { Sent = 604800, Received = 0 });

        // Two saved scans with differences, and a second site.
        await Task.Delay(1100);
        h.AddHost("192.168.1.200", "02:11:22:33:44:55", ping: 3);
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        await h.Vm.Scanner.StartCommand.ExecuteAsync(null);
        h.Vm.Sites.NewName = russian ? "Объект 2 - склад" : "Site 2 - warehouse";
        h.Vm.Sites.CreateCommand.Execute(null);
        h.Vm.Sites.SelectedSite = h.Vm.Sites.Sites.Single(s => s.IsActive);

        // A note with a file, and a folder with a commented file, so that those tabs have something to show.
        var attachment = h.Directory.File("backup.cfg");
        File.WriteAllText(attachment, "config");
        h.Ui.Typed = "CFG";
        await h.Vm.Sites.Files.NewFolderCommand.ExecuteAsync(null);
        h.Vm.Sites.Files.NewComment = russian ? "Резервная копия коммутатора" : "Backup of the switch";
        await h.Vm.Sites.Files.AddAsync([attachment]);
        h.Vm.Sites.Files.Selected = h.Vm.Sites.Files.Rows.First(r => !r.IsFolder);
        h.Vm.Sites.Chat.Attach([attachment]);
        h.Vm.Sites.Chat.Draft = russian ? "Заменил коммутатор в шкафу 2 и сохранил его настройки." : "Replaced the switch in cabinet 2 and saved its configuration.";
        await h.Vm.Sites.Chat.SendCommand.ExecuteAsync(null);
        h.Vm.CurrentPage = h.Vm.Sites;
        h.Vm.Sites.CompareCommand.Execute(null);
        Assert.NotEmpty(h.Vm.Sites.Changes);

        // The Wi-Fi page with a selected network and some history.
        h.Vm.CurrentPage = h.Vm.Wifi;
        await h.Vm.Wifi.ScanCommand.ExecuteAsync(null);
        await h.Vm.Wifi.ScanCommand.ExecuteAsync(null);
        h.Vm.Wifi.Selected = h.Vm.Wifi.Rows.Single(r => r.Name.StartsWith("Neighbour", StringComparison.Ordinal));

        h.Vm.CurrentPage = h.Vm.Traceroute;
        h.Vm.Traceroute.Target = "10.9.9.9";
        await h.Vm.Traceroute.StartCommand.ExecuteAsync(null);

        // Tools that open real sockets use an interface with the loopback address.
        await h.Vm.Network.StopCommand.ExecuteAsync(null);
        h.Network.Put(FakeNetwork.Ethernet(FakeNetwork.Address("127.0.0.1/8", Core.Net.AddressOrigin.Dhcp)) with { Gateways = [A("127.0.0.254")] });
        await h.Vm.Network.RefreshAsync();
        h.Vm.CurrentPage = h.Vm.Onvif;
        h.Vm.Onvif.Seconds = 1;
        await h.Vm.Onvif.StartCommand.ExecuteAsync(null);
        h.Vm.Onvif.Selected = h.Vm.Onvif.Devices.Single();
        await h.Vm.Onvif.ReadDetailsCommand.ExecuteAsync(null);
        h.Vm.Onvif.FavoriteCommand.Execute(null);
        h.Vm.CurrentPage = h.Vm.Upnp;
        h.Vm.Upnp.Seconds = 1;
        await h.Vm.Upnp.StartCommand.ExecuteAsync(null);
        h.Vm.Upnp.Selected = h.Vm.Upnp.Devices.Single();
        await h.Vm.Upnp.ReadDescriptionCommand.ExecuteAsync(null);
        h.Vm.Upnp.FavoriteCommand.Execute(null);
        h.Vm.CurrentPage = h.Vm.Rtsp;
        h.Vm.Rtsp.Url = $"rtsp://127.0.0.1:{cameraPort}/Streaming/Channels/101";
        h.Vm.Rtsp.VideoSeconds = 1;
        await h.Vm.Rtsp.CheckVideoCommand.ExecuteAsync(null);
        h.Vm.CurrentPage = h.Vm.Snmp;
        h.Vm.Snmp.Host = "127.0.0.1";
        h.Vm.Snmp.Port = agentPort;
        h.Vm.Snmp.Input.Community = Core.Tests.FakeSnmpAgent.Community;
        await h.Vm.Snmp.QueryCommand.ExecuteAsync(null);
        Assert.NotNull(h.Vm.Snmp.Result);
        // A switch with its tables, a profile for it, and a camera known in the device list.
        var infrastructure = h.Vm.Infrastructure;
        infrastructure.Profiles.Name = russian ? "Коммутаторы объекта" : "Site switches";
        infrastructure.Profiles.Version = infrastructure.Profiles.Versions[1];
        infrastructure.Profiles.Community = Core.Tests.FakeSnmpAgent.Community;
        infrastructure.Profiles.Port = switchPort;
        infrastructure.Profiles.SaveCommand.Execute(null);
        Assert.Single(infrastructure.Profiles.Rows);
        h.Services.Inventory.Update(new Core.Inventory.DeviceRecord
        {
            IpAddress = A("127.0.0.51"), Mac = MacAddress.Parse(LabNetwork.Camera1), Description = "Gate camera", Category = Core.Inventory.DeviceCategory.Camera,
        });
        infrastructure.Switches.NewAddress = "127.0.0.1";
        infrastructure.Switches.AddCommand.Execute(null);
        await infrastructure.Switches.ReadCommand.ExecuteAsync(null);
        Assert.NotEmpty(infrastructure.Switches.Interfaces);
        infrastructure.Finder.Query = "127.0.0.51";
        infrastructure.Finder.FindCommand.Execute(null);
        Assert.NotEmpty(infrastructure.Finder.Cards);
        h.Vm.CurrentPage = infrastructure;
        infrastructure.Neighbors.Seconds = 5;
        var listening = infrastructure.Neighbors.ListenCommand.ExecuteAsync(null);
        await Harness.Until(() => infrastructure.Neighbors.IsRunning);
        await Task.Delay(300);
        infrastructure.Neighbors.Stop();
        await listening;

        // A finished capture with a packet opened.
        h.Vm.CurrentPage = h.Vm.Capture;
        h.Vm.Capture.Method.Method = h.Vm.Capture.Method.Methods[1];
        var capturing = h.Vm.Capture.StartCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Vm.Capture.Rows.Count == 4);
        h.Vm.Capture.Stop();
        await capturing;
        h.Vm.Capture.SelectedPacket = h.Vm.Capture.Rows[2];

        h.Vm.CurrentPage = h.Vm.Topology;
        await h.Vm.Topology.RefreshAsync();
        await Harness.Until(() => h.Vm.Topology.Graph is { Edges.Count: > 0 });
        h.Vm.Topology.Search = "sw-access";

        h.Vm.Devices.SelectedRow = h.Vm.Devices.Rows.Single(r => r.Ip == "127.0.0.1");
        return h;
    }

    [AvaloniaTheory]
    // The smallest window: about what a 1920x1080 screen offers at 200 % scaling.
    [InlineData(true, 880, 500)]
    [InlineData(false, 880, 500)]
    // A 1366x768 screen at 125 % and a 1920x1080 screen at 150 %.
    [InlineData(true, 1093, 580)]
    [InlineData(true, 1280, 680)]
    [InlineData(false, 1280, 680)]
    [InlineData(true, 1240, 800)]
    [InlineData(false, 1240, 800)]
    // Wide enough to lay out every table column; columns scrolled out of view are not measured.
    [InlineData(true, 2200, 800)]
    [InlineData(false, 2200, 800)]
    public async Task Every_text_fits_and_nothing_stays_untranslated(bool russian, double width, double height)
    {
        await using var service = Loopback.DeviceService();
        await using var responder = Loopback.Onvif(service.Port);
        await using var camera = new FakeStreamingCamera();
        await using var description = Loopback.UpnpDevice();
        await using var upnp = Loopback.Ssdp(description.Port);
        await using var agent = new FakeSnmpAgent();
        await using var switchAgent = LabNetwork.AccessSwitch();
        await using var h = await PopulatedAsync(russian, width, height, responder.EndPoint, camera.Port, upnp.EndPoint, agent.Port, switchAgent.Port);

        // Packets are shown with the names their protocols use, like in any analyser.
        var packetTexts = h.Vm.Capture.Rows.SelectMany(r => new[] { r.Info, r.Source, r.Destination })
            .Concat(h.Vm.Capture.Details.SelectMany(s => s.Fields.SelectMany(f => new[] { f.Label, f.Value, s.Name })))
            .Append(h.Vm.Capture.Hex)
            .ToHashSet(StringComparer.Ordinal);
        bool Data(string text) => IsData(text) || packetTexts.Contains(text);
        var problems = new List<string>();
        var english = new SortedSet<string>(StringComparer.Ordinal);

        async Task ExamineAsync(string name)
        {
            await h.ScreenshotAsync($"{(russian ? "ru" : "en")}-{width:0}-{name}");
            problems.AddRange(LayoutAudit.Find(h.Window, Data).Select(p => $"{name}: {p}"));

            // In a window of ordinary size a table page fills it exactly, without scrolling as a whole.
            if (height >= 800 && h.Window.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault(s => s.Name == "PageScroll" && s.IsEffectivelyVisible) is { } whole
                && whole.Extent.Height > whole.Viewport.Height + 1)
            {
                problems.Add($"{name}: the page scrolls by {whole.Extent.Height - whole.Viewport.Height:0} px");
            }

            // Tables and the address grid must keep a usable height, however small the window is.
            foreach (var area in h.Window.GetVisualDescendants().OfType<Control>()
                         .Where(c => c is DataGrid or ScrollViewer { Name: "TileScroll" } && c.IsEffectivelyVisible && c.Bounds.Height < 140))
            {
                problems.Add($"{name}: {area.GetType().Name} is only {area.Bounds.Height:0} px high");
            }
            if (russian)
            {
                foreach (var block in h.Window.GetVisualDescendants().OfType<TextBlock>())
                {
                    if (block.IsEffectivelyVisible && block.Text is { } text && !Data(text) && EnglishPhrase.IsMatch(text))
                    {
                        english.Add($"{name}: {text}");
                    }
                }
            }
        }

        foreach (var page in h.Vm.Pages)
        {
            h.Vm.CurrentPage = page;
            await Harness.SettleAsync(250);
            await ExamineAsync(page.GetType().Name.Replace("ViewModel", string.Empty));
            if (page == h.Vm.Wifi)
            {
                var wifiTabs = h.Window.GetVisualDescendants().OfType<TabControl>().Single();
                foreach (var (index, name) in new[] { (1, "WifiChannels"), (2, "WifiSignal"), (3, "WifiSaved"), (4, "WifiConnection") })
                {
                    wifiTabs.SelectedIndex = index;
                    await Harness.SettleAsync(250);
                    if (index == WifiViewModel.SavedTab)
                    {
                        // With a password on screen, the fullest state of the tab.
                        h.Vm.Wifi.SelectedProfile = h.Vm.Wifi.Profiles.Single(p => p.Name == "Workshop router");
                        await h.Vm.Wifi.ShowKeyCommand.ExecuteAsync(null);
                        Assert.True(h.Vm.Wifi.IsKeyShown);
                        await Harness.SettleAsync(200);
                    }

                    if (index == 4)
                    {
                        await h.Vm.Wifi.Connection.ShowNetworkNameCommand.ExecuteAsync(null);
                        await Harness.SettleAsync(400);
                    }

                    await ExamineAsync(name);
                    await ScrollThroughAsync(name);
                }

                wifiTabs.SelectedIndex = 0;
                await Harness.SettleAsync(150);
            }

            if (page == h.Vm.Sites)
            {
                var tabs = h.Window.GetVisualDescendants().OfType<TabControl>().Single();
                foreach (var (tab, name) in new[] { (1, "SitesResults"), (2, "SitesNotes"), (3, "SitesFiles"), (4, "SitesHistory"), (5, "SitesScans") })
                {
                    tabs.SelectedIndex = tab;
                    await Harness.SettleAsync(250);
                    await ExamineAsync(name);
                    await ScrollThroughAsync(name);
                }

                tabs.SelectedIndex = 0;
                await Harness.SettleAsync(150);
            }

            await ScrollThroughAsync(page.GetType().Name.Replace("ViewModel", string.Empty));
            if (page == h.Vm.Infrastructure)
            {
                // Every tab, and every table of the switch.
                var inner = h.Window.GetVisualDescendants().OfType<TabControl>().Last();
                h.Vm.Infrastructure.Tab = InfrastructureViewModel.SwitchesTab;
                await Harness.SettleAsync(200);
                inner = h.Window.GetVisualDescendants().OfType<TabControl>().Last();
                for (var index = 0; index < 6; index++)
                {
                    inner.SelectedIndex = index;
                    await Harness.SettleAsync(200);
                    await ExamineAsync($"Switch{index}");
                }

                foreach (var (tab, name) in new[] { (InfrastructureViewModel.FindTab, "Find"), (InfrastructureViewModel.PoeTab, "Poe"), (InfrastructureViewModel.NeighborsTab, "Cable"), (InfrastructureViewModel.ProfilesTab, "Profiles") })
                {
                    h.Vm.Infrastructure.Tab = tab;
                    await Harness.SettleAsync(250);
                    await ExamineAsync(name);
                    await ScrollThroughAsync(name);
                }

                h.Vm.Infrastructure.Tab = InfrastructureViewModel.SwitchesTab;
                await Harness.SettleAsync(150);
            }

            if (page == h.Vm.Scanner)
            {
                // The change log that the device details cover.
                h.Vm.Scanner.CloseDetailsCommand.Execute(null);
                await Harness.SettleAsync(250);
                Assert.False(h.Vm.Scanner.IsLogEmpty);
                await ExamineAsync("ScannerLog");
                await ScrollThroughAsync("ScannerLog");
            }

            if (page == h.Vm.Snmp)
            {
                h.Vm.Snmp.Input.Version = h.Vm.Snmp.Input.Versions[1];
                await Harness.SettleAsync(200);
                await ExamineAsync("SnmpUser");
                await ScrollThroughAsync("SnmpUser");
            }
        }

        // Pages longer than the window: examine the lower parts too.
        async Task ScrollThroughAsync(string name)
        {
            var scrollers = h.Window.GetVisualDescendants().OfType<ScrollViewer>()
                .Where(s => s.IsEffectivelyVisible && s.Viewport.Height > 150 && s.Extent.Height > s.Viewport.Height + 20 && s.Bounds.Width > 250)
                .ToList();
            foreach (var scroller in scrollers)
            {
                for (var offset = scroller.Viewport.Height * 0.9; offset < scroller.Extent.Height; offset += scroller.Viewport.Height * 0.9)
                {
                    scroller.Offset = new Avalonia.Vector(0, offset);
                    await Harness.SettleAsync(120);
                    await ExamineAsync($"{name}{offset:0}");
                }

                scroller.Offset = default;
            }
        }

        foreach (var (title, message, confirm) in new[]
                 {
                     (L.T("Reset settings"), L.T("Restore all settings, subnets and port profiles to their defaults? Devices and favorites are kept."), L.T("Reset")),
                     (L.T("Update vendor database"), L.T("Download the current MAC address registry from standards-oui.ieee.org (about 6 MB)? Internet access is required."), L.T("Download")),
                 })
        {
            await ExamineDialogAsync(h.Window.BuildDialog(title, message, confirm, L.T("Cancel")));
        }

        // The questions about profiles have three buttons or a text field.
        await ExamineDialogAsync(h.Window.BuildQuestion(L.T("Close the program"), L.T("The guest profile holds data that has not been saved: settings, devices, results, notes or files. Save it as a profile? Without saving it is deleted."), L.T("Save as a profile"), L.T("Do not save")));
        await ExamineDialogAsync(h.Window.BuildQuestion(L.T("Switch profile"), L.F("Profile '{0}' has changes. Update the profile with them? Without updating it stays as it was last saved. Notes and files are already saved.", "Site"), L.T("Update the profile"), L.T("Do not update")));
        await ExamineDialogAsync(h.Window.BuildPrompt(L.T("Save as a profile"), L.T("Name of the profile, for example the customer or the site:"), L.T("Save"), string.Empty));

        async Task ExamineDialogAsync(Window dialog)
        {
            dialog.Show();
            await Harness.SettleAsync(200);
            problems.AddRange(LayoutAudit.Find(dialog).Select(p => $"dialog: {p}"));
            dialog.Close();
        }

        Assert.True(problems.Count == 0, $"{problems.Count} text(s) do not fit:\n" + string.Join('\n', problems.Distinct()));
        Assert.True(english.Count == 0, "Untranslated texts:\n" + string.Join('\n', english));
    }
}

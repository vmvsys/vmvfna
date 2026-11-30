using Avalonia.Headless.XUnit;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.App.ViewModels;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Core.Tests;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.App.Tests;

public class ProfileUiTests
{
    [AvaloniaFact]
    public async Task Notes_and_files_belong_to_the_profile_and_move_with_the_guest_when_it_is_saved()
    {
        using var directory = new TempDirectory();
        await using var h = await new Harness(directory).ShowAsync();
        var page = h.Vm.Sites;
        var backup = directory.File("router.rsc");
        File.WriteAllText(backup, "config");
        Assert.False(h.Vm.HasUnsavedChanges);

        // A folder, a file with a comment, and its full path for a restore dialog.
        h.Ui.Typed = "Routers";
        await page.Files.NewFolderCommand.ExecuteAsync(null);
        page.Files.Selected = page.Files.Rows.Single();
        await page.Files.OpenCommand.ExecuteAsync(null);
        page.Files.NewComment = "before the update";
        h.Ui.Files.Add(backup);
        await page.Files.AddFilesCommand.ExecuteAsync(null);
        Assert.False(page.IsError, page.Message);
        page.Files.Selected = page.Files.Rows.Single();
        Assert.Equal("before the update", page.Files.Comment);
        await page.Files.CopyPathCommand.ExecuteAsync(null);
        Assert.EndsWith(Path.Combine("Files", "Routers", "router.rsc"), h.Ui.Clipboard);
        Assert.Equal("config", File.ReadAllText(h.Ui.Clipboard!));

        page.Files.Comment = "firmware 7.1";
        page.Files.SaveCommentCommand.Execute(null);
        Assert.Equal("firmware 7.1", File.ReadAllText(h.Ui.Clipboard + ".txt").Trim());

        page.Chat.Draft = "Updated the router";
        page.Chat.Attach([backup]);
        await page.Chat.SendCommand.ExecuteAsync(null);
        var note = Assert.Single(page.Chat.Notes);
        Assert.Equal("router.rsc", Assert.Single(note.Files).Name);
        Assert.Empty(page.Chat.Draft);

        // Notes and files alone make the guest worth keeping.
        Assert.True(h.Vm.HasUnsavedChanges);
        h.Ui.Typed = "Plant";
        Assert.True(await h.Vm.SaveProfileAsync());
        var folder = h.Services.Sites.ContentDirectory(h.Services.Sites.Active.Id);
        Assert.True(File.Exists(Path.Combine(folder, "Files", "Routers", "router.rsc")));
        page.SelectedSite = page.Sites.Single(s => s.Name == "Plant");
        Assert.Equal("Updated the router", Assert.Single(page.Chat.Notes).Text);
        Assert.NotEmpty(page.History);
        h.Vm.CurrentPage = page;
        await h.ScreenshotAsync("profile");

        // Another profile shows its own.
        h.Ui.Answer = true;
        await h.Vm.OpenGuestAsync();
        Assert.Empty(page.Chat.Notes);
        Assert.Empty(page.Files.Rows);
    }

    [AvaloniaFact]
    public async Task Opening_a_profile_applies_its_network_settings_after_one_confirmation()
    {
        using var directory = new TempDirectory();
        await using var h = await new Harness(directory).ShowAsync();
        var network = h.Vm.Network;
        await network.RefreshAsync();
        await network.ToggleDhcpCommand.ExecuteAsync(null);
        network.StaticAddress = "10.20.0.5";
        network.StaticMask = "255.255.255.0";
        network.StaticGateway = "10.20.0.1";
        await network.ApplyStaticCommand.ExecuteAsync(null);
        Assert.False(network.IsError, network.Message);
        Assert.False(h.Network.Eth.DhcpEnabled);
        h.Ui.Typed = "Plant";
        Assert.True(await h.Vm.SaveProfileAsync());
        var plant = h.Services.Sites.Active;
        Assert.Equal(A("10.20.0.5"), plant.Settings.Network.Static!.Address);

        // Leaving offers to give the interface back to DHCP.
        h.Ui.Confirmations.Clear();
        h.Ui.Messages.Clear();
        await h.Vm.OpenGuestAsync();
        Assert.Contains(h.Ui.Messages, m => m.Contains("goes back to DHCP"));
        Assert.True(h.Network.Eth.DhcpEnabled);
        Assert.False(h.Vm.HasUnsavedChanges);

        h.Ui.Messages.Clear();
        await h.Vm.OpenProfileAsync(plant.Id);
        var question = Assert.Single(h.Ui.Messages);
        Assert.Contains("10.20.0.5/24", question);
        Assert.False(h.Network.Eth.DhcpEnabled);
        Assert.False(h.Vm.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public async Task A_backup_holds_the_profiles_and_restoring_it_closes_the_program()
    {
        using var directory = new TempDirectory();
        using var elsewhere = new TempDirectory();
        var zip = elsewhere.File("all.zip");
        await using (var h = await new Harness(directory).ShowAsync())
        {
            h.Vm.Sites.Chat.Draft = "first site";
            await h.Vm.Sites.Chat.SendCommand.ExecuteAsync(null);
            h.Ui.Typed = "First";
            Assert.True(await h.Vm.SaveProfileAsync());
            h.Ui.SavePath = zip;
            await h.Vm.Sites.BackUpCommand.ExecuteAsync(null);
            Assert.False(h.Vm.Sites.IsError, h.Vm.Sites.Message);
            Assert.True(new FileInfo(zip).Length > 100);
        }

        using var other = new TempDirectory();
        await using (var h = await new Harness(other).ShowAsync())
        {
            h.Ui.OpenPath = zip;
            await h.Vm.Sites.RestoreCommand.ExecuteAsync(null);
            Assert.True(h.Ui.Closed, h.Vm.Sites.Message);
        }

        await using var restarted = await new Harness(other).ShowAsync();
        var profile = Assert.Single(restarted.Services.Sites.Sites);
        Assert.Equal("First", profile.Name);
        restarted.Vm.Sites.SelectedSite = restarted.Vm.Sites.Sites.Single(s => s.Id == profile.Id);
        Assert.Equal("first site", Assert.Single(restarted.Vm.Sites.Chat.Notes).Text);
    }

    [AvaloniaFact]
    public async Task The_next_visit_shows_the_saved_scan_and_marks_what_changed()
    {
        using var directory = new TempDirectory();
        string id;
        await using (var h = await new Harness(directory).ShowAsync())
        {
            await ScanAsync(h);
            h.Ui.Typed = "Plant";
            Assert.True(await h.Vm.SaveProfileAsync());
            id = h.Services.Sites.Active.Id;

            // Saving also leaves the lease and the routes of the visit behind.
            Assert.Contains(h.Services.Results.Load(), r => r.Tool == ResultTools.Dhcp);
            Assert.Contains(h.Services.Results.Load(), r => r.Tool == ResultTools.Routes);
        }

        await using var again = await new Harness(directory).ShowAsync();
        again.RemoveHost("192.168.1.23");
        again.AddHost("192.168.1.200", "02:11:22:33:44:55", ping: 3);
        await again.Vm.OpenProfileAsync(id);

        // What was there at the last visit is on the screen before anything is sent.
        var scanner = again.Vm.Scanner;
        Assert.Equal("192.168.1.0/24", scanner.SubnetText);
        Assert.True(scanner.Tiles.Single(t => t.Label == "23").IsResponded);
        Assert.Contains(scanner.Log, l => l.Text.StartsWith("Saved scan of", StringComparison.Ordinal));
        Assert.False(again.Vm.HasUnsavedChanges);

        again.Vm.CurrentPage = scanner;
        await scanner.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();

        Assert.True(scanner.Tiles.Single(t => t.Label == "200").IsResponded);
        Assert.True(scanner.Tiles.Single(t => t.Label == "200").IsChanged);
        Assert.True(scanner.Tiles.Single(t => t.Label == "23").IsNoResponse);
        Assert.Contains(scanner.Log, l => l.IsAppeared && l.Text.Contains("192.168.1.200"));
        Assert.Contains(scanner.Log, l => l.IsVanished && l.Text.Contains("192.168.1.23"));
        Assert.DoesNotContain(scanner.Log, l => l.Text.Contains("192.168.1.50 "));
        Assert.True(again.Vm.HasUnsavedChanges);
        await again.ScreenshotAsync("scanner-visit");
    }

    [AvaloniaFact]
    public async Task Results_of_the_tools_are_compared_and_one_press_away()
    {
        await using var h = await new Harness().ShowAsync();
        static ToolResult Run(DateTimeOffset taken, string firmware, params string[] others) => new()
        {
            Tool = ResultTools.Onvif,
            Subject = "Ethernet",
            Taken = taken,
            Items = [.. others.Prepend("192.168.1.64").Select(a => new ResultItem(a, a, [new ResultField("Firmware", a.EndsWith("64", StringComparison.Ordinal) ? firmware : "1")]))],
        };
        h.Vm.CurrentPage = h.Vm.Onvif;
        Assert.Null(h.Vm.PageResults);

        h.Services.KeepResult(Run(DateTimeOffset.Now.AddDays(-20), "5.1", "192.168.1.65"));
        h.Services.KeepResult(Run(DateTimeOffset.Now, "5.2", "192.168.1.66"));
        await Harness.SettleAsync();

        Assert.Contains("changed 1, new 1, gone 1", h.Vm.PageResults);
        Assert.True(h.Vm.HasUnsavedChanges);
        h.Vm.ShowPageResultsCommand.Execute(null);
        await Harness.SettleAsync();

        Assert.Same(h.Vm.Sites, h.Vm.CurrentPage);
        Assert.Equal(SitesViewModel.ResultsTab, h.Vm.Sites.Tab);
        var results = h.Vm.Sites.Results;
        Assert.Equal(["Changed", "New", "Gone"], results.Rows.Select(r => r.Status));
        Assert.Equal("Firmware: 5.1 -> 5.2", results.Rows[0].Details);
        await h.ScreenshotAsync("results");
        results.ShowUnchanged = true;
        Assert.Equal(3, results.Rows.Count);
    }

    [AvaloniaFact]
    public async Task What_a_running_tool_found_stays_with_the_profile_it_ran_for()
    {
        await using var h = await new Harness().ShowAsync();
        h.Ui.Typed = "First";
        Assert.True(await h.Vm.SaveProfileAsync());
        var first = h.Services.Sites.Active.Id;
        h.Vm.CurrentPage = h.Vm.Scanner;
        h.Vm.Scanner.SubnetText = "192.168.1.0/24";
        var loop = h.Vm.Scanner.LoopCommand.ExecuteAsync(null);
        await Harness.Until(() => h.Services.Sites.Scans(first).LoadAll().Count > 0);

        h.Ui.Choice = DialogAnswer.Yes;
        await h.Vm.OpenGuestAsync();
        await loop;
        await Harness.SettleAsync(300);

        Assert.True(h.Services.Sites.IsGuest);
        Assert.Empty(h.Services.Sites.Scans(h.Services.Sites.Active.Id).LoadAll());
        Assert.NotEmpty(h.Services.Sites.Scans(first).LoadAll());
        Assert.False(h.Vm.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public async Task Measurements_of_a_running_monitor_are_asked_about_at_closing_unless_the_question_is_switched_off()
    {
        var h = await new Harness().ShowAsync();
        h.Ui.Typed = "Plant";
        Assert.True(await h.Vm.SaveProfileAsync());
        h.Vm.AddToMonitor(A("192.168.1.1"), "gw");
        h.Vm.Monitor.StartCommand.Execute(null);
        await Harness.Until(() => h.Services.Monitor.Stats.Any(s => s.Sent > 0));

        h.Ui.Choices.Enqueue(DialogAnswer.Cancel);
        h.Window.Close();
        await Harness.Until(() => h.Ui.Questions.Count == 1);
        Assert.True(h.Window.IsVisible);
        Assert.Contains(h.Services.Results.Load(), r => r.Tool == ResultTools.Monitor);

        h.Window.SkipProfileQuestion = true;
        h.Window.Close();
        await Harness.Until(() => !h.Window.IsVisible);
        Assert.Single(h.Ui.Questions);
        await h.DisposeAsync();
    }

    private static async Task ScanAsync(Harness h)
    {
        h.Vm.OpenScanner(S("192.168.1.0/24"));
        await h.Vm.Scanner.StartCommand.ExecuteAsync(null);
        await Harness.SettleAsync();
    }
}

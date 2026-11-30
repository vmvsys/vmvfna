using FieldNetworkAssistant.Core.Sites;

namespace FieldNetworkAssistant.Core.Tests;

public sealed class ToolResultTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private static ResultItem Item(string key, params (string Name, string Value, bool Compared)[] fields) =>
        new(key, key, [.. fields.Select(f => new ResultField(f.Name, f.Value, f.Compared))]);

    private static ToolResult Run(DateTimeOffset taken, params ResultItem[] items) =>
        new() { Tool = ResultTools.Onvif, Subject = "Ethernet", Taken = taken, Items = [.. items] };

    [Fact]
    public void Two_runs_show_what_is_new_gone_and_changed()
    {
        var before = Run(DateTimeOffset.Now.AddDays(-30),
            Item("10.0.0.1", ("Model", "A", true), ("Signal", "-50", false), ("Firmware", "1.0", true)),
            Item("10.0.0.2", ("Model", "B", true)),
            Item("10.0.0.3", ("Model", "C", true)));
        var after = Run(DateTimeOffset.Now,
            Item("10.0.0.1", ("Model", "A", true), ("Signal", "-70", false), ("Firmware", "2.0", true)),
            Item("10.0.0.3", ("Model", "", true)),
            Item("10.0.0.4", ("Model", "D", true)));

        var compared = ResultComparer.Compare(before, after);

        Assert.Equal(
            [("10.0.0.1", ResultStatus.Changed), ("10.0.0.4", ResultStatus.Added), ("10.0.0.2", ResultStatus.Removed), ("10.0.0.3", ResultStatus.Unchanged)],
            compared.Select(c => (c.Key, c.Status)));
        Assert.Equal(new FieldChange("Firmware", "1.0", "2.0"), Assert.Single(compared[0].Changes));
        Assert.All(ResultComparer.Compare(null, after), i => Assert.Equal(ResultStatus.Unchanged, i.Status));
    }

    [Fact]
    public void Runs_are_kept_as_files_and_a_quick_repeat_adds_nothing()
    {
        var history = new ResultHistory(_dir.File("results"));
        var first = Run(DateTimeOffset.Now.AddDays(-2), Item("a", ("Model", "A", true)));

        Assert.Null(history.Add(first));
        Assert.Null(history.Add(first with { Taken = first.Taken.AddMinutes(5) }));
        Assert.Single(history.Load());

        // The same on a later visit is kept: it says that it was still so then.
        Assert.Null(history.Add(first with { Taken = DateTimeOffset.Now.AddDays(-1) }));
        Assert.Null(history.Add(Run(DateTimeOffset.Now, Item("b", ("Model", "B", true)))));
        Assert.Null(history.Add(Run(DateTimeOffset.Now)));
        Assert.Null(history.Add(first with { Tool = "..", Taken = DateTimeOffset.Now }));

        var all = history.Load();
        Assert.Equal(3, all.Count);
        Assert.Equal("b", all[0].Items.Single().Key);
        Assert.Equal(3, Directory.GetFiles(_dir.File("results/onvif"), "*.json", SearchOption.AllDirectories).Length);
        var series = Assert.Single(history.Series());
        Assert.Equal(series.Runs.Select(r => r.Time).OrderDescending(), series.Runs.Select(r => r.Time));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(series.Runs[0].Path)!, "2000-01-01 00-00-00.000.json"), "junk");
        File.WriteAllText(_dir.File("results/onvif/junk.json"), "junk");
        Assert.Equal(3, history.Load(ResultTools.Onvif).Count);
        Assert.Empty(history.Load(ResultTools.Upnp));
    }

    [Fact]
    public void Only_the_latest_runs_of_a_subject_are_kept()
    {
        var history = new ResultHistory(_dir.File("results"));
        var start = DateTimeOffset.Now.AddDays(-200);
        for (var i = 0; i < ResultHistory.MaxRunsPerSubject + 3; i++)
        {
            Assert.Null(history.Add(Run(start.AddDays(i), Item("a", ("Model", "A", true)))));
        }

        var runs = Assert.Single(history.Series()).Runs;
        Assert.Equal(ResultHistory.MaxRunsPerSubject, runs.Count);
        Assert.Equal(start.AddDays(3).LocalDateTime, runs[^1].Time, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Subjects_that_are_not_file_names_are_still_kept()
    {
        var history = new ResultHistory(_dir.File("results"));
        var run = Run(DateTimeOffset.Now, Item("a")) with { Subject = "rtsp://10.0.0.1:554/a/b?c=1" };
        Assert.Null(history.Add(run));
        Assert.Equal(run.Subject, Assert.Single(history.Load()).Subject);

        // Alike at the start, yet two subjects.
        Assert.Null(history.Add(run with { Subject = run.Subject.Replace('?', '*') }));
        Assert.Equal(2, history.Series().Count);
    }
}

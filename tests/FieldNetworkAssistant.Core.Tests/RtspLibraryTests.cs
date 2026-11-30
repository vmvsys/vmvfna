using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Security;

namespace FieldNetworkAssistant.Core.Tests;

public class RtspLibraryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RtspManufacturer Maker(string id) => RtspLibrary.BuiltIn.Manufacturers.Single(m => m.Id == id);

    private static string[] Paths(string id, int channel = 1, string? profile = null)
    {
        var maker = Maker(id);
        return [.. RtspLibrary.Candidates(maker, channel, profile is null ? null : maker.Profiles.Single(p => p.Id == profile)).Select(c => c.Path)];
    }

    [Fact]
    public void Every_entry_has_a_source_and_a_usable_path()
    {
        var library = RtspLibrary.BuiltIn;

        string[] required = ["hikvision", "dahua", "uniview", "axis", "hanwha", "bosch", "vivotek", "tplink", "reolink", "milesight", "tiandy", "provision-isr"];
        Assert.All(required, id => Assert.Contains(library.Manufacturers, m => m.Id == id));
        Assert.NotEmpty(library.Verified);
        foreach (var maker in library.Manufacturers)
        {
            foreach (var profile in maker.Profiles)
            {
                Assert.All(profile.Sources, s => Assert.StartsWith("https://", s.Url, StringComparison.Ordinal));
                Assert.Contains(profile.Confidence, new[] { "high", "medium", "low" });

                // Nothing without a document of the maker is presented as certain.
                if (!profile.IsOfficial)
                {
                    Assert.NotEqual("high", profile.Confidence);
                    Assert.NotEmpty(profile.NotesEn);
                }

                Assert.Equal(profile.NotesEn.Length > 0, profile.NotesRu.Length > 0);
            }

            foreach (var candidate in RtspLibrary.Candidates(maker, 2))
            {
                Assert.DoesNotContain('{', candidate.Path);
                Assert.True(RtspUrl.TryParse(RtspUrl.Compose("192.0.2.10", candidate.Profile.Port, candidate.Path), out var url, out _), candidate.Path);
                Assert.Equal(candidate.Path, url.PathAndQuery);
            }
        }

        Assert.Equal(library.Manufacturers.SelectMany(m => m.Profiles).Count(), library.Manufacturers.SelectMany(m => m.Profiles).Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public void Channels_are_numbered_as_each_maker_documents()
    {
        Assert.Equal(["/Streaming/Channels/1701", "/Streaming/Channels/1702"], Paths("hikvision", 17));
        Assert.Equal(["/cam/realmonitor?channel=2&subtype=0", "/cam/realmonitor?channel=2&subtype=1"], Paths("dahua", 2, "dahua-realmonitor"));
        Assert.Equal(["/unicast/c10/s0/live", "/unicast/c10/s1/live"], Paths("uniview", 10, "uniview-nvr"));

        // Counted from zero in the path, from one for the user.
        Assert.Equal(["/LiveChannel/0/media.smp"], Paths("hanwha", 1, "hanwha-recorder"));
        Assert.Equal(["/Preview_03_main", "/Preview_03_sub"], Paths("reolink", 3, "reolink-preview"));
        Assert.Equal(["/media/video1", "/media/video2", "/media/video3"], Paths("uniview", 5, "uniview-ipc"));
    }

    [Fact]
    public void Official_paths_come_first()
    {
        var candidates = RtspLibrary.Candidates(Maker("dahua"));

        Assert.True(candidates[0].Profile.IsOfficial);
        Assert.False(candidates[^1].Profile.IsOfficial);
        Assert.Contains("unofficial", candidates[^1].Profile.Title);
        Assert.Equal(candidates.Count, candidates.Select(c => c.Path).Distinct().Count());
    }

    [Theory]
    [InlineData("HIKVISION", "hikvision")]
    [InlineData("Hangzhou Hikvision Digital Technology Co.,Ltd.", "hikvision")]
    [InlineData("AXIS", "axis")]
    [InlineData("Hanwha Vision", "hanwha")]
    [InlineData("TP-LINK TECHNOLOGIES CO.,LTD.", "tplink")]
    [InlineData("Zhejiang Dahua Technology Co., Ltd.", "dahua")]
    [InlineData("Praxis Networks", null)]
    [InlineData("", null)]
    public void The_maker_is_recognised_from_the_names_devices_give(string name, string? expected) =>
        Assert.Equal(expected, RtspLibrary.BuiltIn.Find(null, name)?.Id);

    [Fact]
    public void A_user_file_extends_the_library_and_cannot_smuggle_another_host()
    {
        using var folder = new TempDirectory();
        var file = folder.File("rtsp-paths.json");
        const string source = """ "sources": [ { "title": "Manual", "publisher": "Acme", "url": "https://acme.example/manual", "official": true } ] """;
        File.WriteAllText(file, $$"""
            { "version": 1, "manufacturers": [ { "id": "acme", "name": "Acme", "profiles": [
              { "id": "acme-1", "family": "A-series", "streams": [ { "id": "main", "path": "/live" } ], {{source}} } ] } ] }
            """);

        var extended = RtspLibrary.Load(file);
        Assert.Null(extended.UserFileProblem);
        Assert.Equal("acme", extended.Find("ACME")!.Id);
        Assert.NotNull(extended.Find("Hikvision"));

        File.WriteAllText(file, $$"""
            { "version": 1, "manufacturers": [ { "id": "evil", "name": "Evil", "profiles": [
              { "id": "evil-1", "family": "x", "streams": [ { "id": "main", "path": "/@192.0.2.66/live" } ], {{source}} } ] } ] }
            """);
        var refused = RtspLibrary.Load(file);
        Assert.Contains("evil-1", refused.UserFileProblem);
        Assert.Null(refused.Find("Evil"));
    }

    [Fact]
    public async Task The_search_stops_at_the_first_path_that_describes_a_stream()
    {
        await using var camera = new FakeRtspServer((line, _) => line.Split(' ')[0] switch
        {
            "OPTIONS" => FakeRtspServer.Reply(200),
            "DESCRIBE" when line.Contains("/Streaming/Channels/102", StringComparison.Ordinal) =>
                FakeRtspServer.Reply(200, body: Samples.Sdp, headers: ["Content-Type: application/sdp"]),
            _ => FakeRtspServer.Reply(404, "Not Found"),
        });

        var result = await Search(camera.Port, RtspLibrary.Candidates(Maker("hikvision")));

        Assert.Equal(RtspSearchEnd.Found, result.End);
        Assert.Equal(2, result.Attempts.Count);
        Assert.True(result.Attempts[1].Works);
        Assert.DoesNotContain(camera.Requests, r => r.Line.StartsWith("SETUP", StringComparison.Ordinal) || r.Line.StartsWith("PLAY", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_search_stops_when_credentials_are_asked_for_or_refused(bool withCredentials)
    {
        await using var camera = new FakeRtspServer((line, _) => line.StartsWith("OPTIONS", StringComparison.Ordinal)
            ? FakeRtspServer.Reply(200)
            : FakeRtspServer.Reply(401, "Unauthorized", headers: ["WWW-Authenticate: Digest realm=\"cam\", nonce=\"abc\""]));

        var result = await Search(camera.Port, RtspLibrary.Candidates(Maker("dahua")), withCredentials ? new DeviceCredential("admin", "wrong") : null);

        Assert.Equal(RtspSearchEnd.Authentication, result.End);
        Assert.Single(result.Attempts);

        // At most one attempt with the password: an account must not be locked.
        Assert.True(camera.Requests.Count(r => r.Headers.ContainsKey("Authorization")) <= 1);
    }

    [Fact]
    public async Task The_search_stops_without_rtsp_and_can_be_cancelled()
    {
        var closed = await Search(1, RtspLibrary.Candidates(Maker("uniview")));
        Assert.Equal(RtspSearchEnd.NoRtsp, closed.End);
        Assert.Single(closed.Attempts);

        await using var camera = new FakeRtspServer((_, _) => FakeRtspServer.Reply(404, "Not Found"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var tried = new List<RtspAttempt>();
        var search = new RtspPathSearch(new RtspTester()).RunAsync(Request(camera.Port, RtspLibrary.Candidates(Maker("uniview"))) with { Pause = TimeSpan.FromSeconds(30) },
            new Immediate(attempt =>
            {
                tried.Add(attempt);
                stop.Cancel();
            }), stop.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        Assert.Single(tried);
    }

    private static RtspPathSearchRequest Request(int port, IReadOnlyList<RtspCandidate> candidates, DeviceCredential? credential = null) => new()
    {
        Host = "127.0.0.1",
        Target = Ipv4Address.Parse("127.0.0.1"),
        Port = port,
        Candidates = candidates,
        Credential = credential,
        Timeout = TimeSpan.FromSeconds(2),
        Pause = TimeSpan.FromMilliseconds(10),
    };

    private static Task<RtspSearchResult> Search(int port, IReadOnlyList<RtspCandidate> candidates, DeviceCredential? credential = null) =>
        new RtspPathSearch(new RtspTester()).RunAsync(Request(port, candidates, credential), null, Ct);

    private sealed class Immediate(Action<RtspAttempt> action) : IProgress<RtspAttempt>
    {
        public void Report(RtspAttempt value) => action(value);
    }
}

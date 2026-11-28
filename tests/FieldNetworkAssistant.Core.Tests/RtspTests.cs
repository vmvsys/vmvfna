using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Rtsp;
using FieldNetworkAssistant.Core.Security;
using static FieldNetworkAssistant.Core.Tests.Ip;

namespace FieldNetworkAssistant.Core.Tests;

public class RtspUrlTests
{
    [Theory]
    [InlineData("rtsp://192.168.1.64", "192.168.1.64", 554, "/")]
    [InlineData("rtsp://192.168.1.64:8554/Streaming/Channels/101", "192.168.1.64", 8554, "/Streaming/Channels/101")]
    [InlineData("RTSP://camera.local/live?channel=1&subtype=0", "camera.local", 554, "/live?channel=1&subtype=0")]
    public void Parses_addresses(string text, string host, int port, string path)
    {
        Assert.True(RtspUrl.TryParse(text, out var url, out _));
        Assert.Equal((host, port, path), (url.Host, url.Port, url.PathAndQuery));
        Assert.Null(url.Embedded);
    }

    [Theory]
    [InlineData("")]
    [InlineData("192.168.1.64")]
    [InlineData("http://192.168.1.64/")]
    [InlineData("rtsps://192.168.1.64/")]
    [InlineData("rtsp://")]
    [InlineData("rtsp://192.168.1.300/")]
    [InlineData("rtsp://192.168.1.64:0/")]
    [InlineData("rtsp://192.168.1.64:70000/")]
    [InlineData("rtsp://bad host/")]
    [InlineData("rtsp://192.168.1.64/a b")]
    [InlineData("rtsp://192.168.1.64/\r\nX: y")]
    public void Rejects_invalid_addresses(string text)
    {
        Assert.False(RtspUrl.TryParse(text, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void Takes_credentials_out_of_the_address()
    {
        Assert.True(RtspUrl.TryParse("rtsp://admin:p%40ss:w@192.168.1.64:554/ch1", out var url, out _));
        Assert.Equal("admin", url.Embedded!.UserName);
        Assert.Equal("p@ss:w", url.Embedded.Password);
        Assert.Equal("rtsp://192.168.1.64:554/ch1", url.RequestUrl);
        Assert.DoesNotContain("p@ss", url.ToString() + url.Embedded);

        Assert.True(RtspUrl.TryParse("rtsp://admin:a@b@192.168.1.64/ch1", out var raw, out _));
        Assert.Equal(("192.168.1.64", "a@b"), (raw.Host, raw.Embedded!.Password));
    }

    [Theory]
    [InlineData("rtsp://10.0.0.1/cam?user=admin&password=Qwerty1&channel=1")]
    [InlineData("rtsp://10.0.0.1:554/user=admin_password=Qwerty1_channel=1_stream=0.sdp")]
    [InlineData("rtsp://10.0.0.1/live?token=Qwerty1")]
    [InlineData("rtsp://admin:Qwerty1@10.0.0.1/live")]
    [InlineData("see rtsp://admin:Qwerty1@10.0.0.1/live in the notes, pwd=Qwerty1")]
    public void Secrets_are_hidden_from_anything_that_is_shown_or_saved(string text)
    {
        var redacted = RtspUrl.Redact(text);
        Assert.DoesNotContain("Qwerty1", redacted);
        Assert.Contains("10.0.0.1", redacted);
    }

    [Fact]
    public void Ordinary_parameters_stay_readable() =>
        Assert.Equal("rtsp://10.0.0.1/cam/realmonitor?channel=1&subtype=0&monkey=1", RtspUrl.Redact("rtsp://10.0.0.1/cam/realmonitor?channel=1&subtype=0&monkey=1"));
}

public class SdpTests
{
    [Fact]
    public void Reads_media_and_codecs()
    {
        var sdp = SdpParser.Parse(Samples.Sdp)!;
        Assert.Equal("Media Presentation", sdp.SessionName);
        Assert.Equal("*", sdp.SessionControl);
        Assert.Equal(2, sdp.Media.Count);
        Assert.Equal("video: H265 90000 Hz, 2560x1440, 25 fps", sdp.Media[0].Summary);
        Assert.Equal("trackID=1", sdp.Media[0].Control);
        Assert.Equal(["PCMA", "MPEG4-GENERIC"], sdp.Media[1].Formats.Select(f => f.Codec));
        Assert.Equal(2, sdp.Media[1].Formats[1].Channels);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html></html>")]
    [InlineData("m=video 0 RTP/AVP 96")]
    public void Other_content_is_not_a_description(string text) => Assert.Null(SdpParser.Parse(text));

    [Fact]
    public void Broken_lines_do_not_stop_the_parser() =>
        Assert.Single(SdpParser.Parse("v=0\r\nm=\r\nm=video x y z\r\na=rtpmap:zz\r\na=fmtp\r\n")!.Media);
}

public class DigestTests
{
    [Fact]
    public void Matches_the_example_of_RFC_2617()
    {
        var challenge = AuthChallenge.Parse("Digest realm=\"testrealm@host.com\", qop=\"auth,auth-int\", nonce=\"dcd98b7102dd2f0e8b11d0f600bfb0c093\", opaque=\"5ccc069c403ebaf9f0171e9517f40e41\"")!;
        var header = DigestAuth.Authorize(challenge, new DeviceCredential("Mufasa", "Circle Of Life"), "GET", "/dir/index.html", clientNonce: "0a4f113b", count: 1);
        Assert.Contains("response=\"6629fae49393a05397450978507c4ef1\"", header);
        Assert.Contains("opaque=\"5ccc069c403ebaf9f0171e9517f40e41\"", header);
        Assert.Contains("nc=00000001", header);
    }

    [Fact]
    public void Prefers_digest_over_basic_and_cannot_inject_headers()
    {
        var strongest = AuthChallenge.Strongest(["Basic realm=\"x\"", "Digest realm=\"x\", nonce=\"n\""])!;
        Assert.True(strongest.IsDigest);
        var header = DigestAuth.Authorize(strongest, new DeviceCredential("a\r\nX: 1\"", "p"), "DESCRIBE", "rtsp://h/");
        Assert.DoesNotContain("\r", header);
        Assert.DoesNotContain("\n", header);
        Assert.Null(AuthChallenge.Strongest(["Negotiate abc", "Digest realm=\"x\""]));
    }
}

public class RtspTesterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Method(string line) => line.Split(' ')[0];

    private static RtspTestRequest Request(int port, DeviceCredential? credential = null, bool allowBasic = false) => new()
    {
        Url = Parse($"rtsp://127.0.0.1:{port}/stream1"),
        Target = A("127.0.0.1"),
        Source = A("127.0.0.1"),
        Credential = credential,
        AllowBasic = allowBasic,
        Timeout = TimeSpan.FromSeconds(2),
    };

    private static RtspUrl Parse(string text)
    {
        Assert.True(RtspUrl.TryParse(text, out var url, out var error), error);
        return url;
    }

    private static FakeRtspServer Camera(Func<string, IReadOnlyDictionary<string, string>, string?>? gate = null) => new((line, headers) =>
    {
        if (gate?.Invoke(line, headers) is { } refusal)
        {
            return refusal;
        }

        return Method(line) switch
        {
            "OPTIONS" => FakeRtspServer.Reply(200, headers: ["Public: OPTIONS, DESCRIBE, SETUP, TEARDOWN", "Server: TestCam/1.0"]),
            "DESCRIBE" => FakeRtspServer.Reply(200, body: Samples.Sdp, headers: ["Content-Type: application/sdp"]),
            "SETUP" => headers["Transport"].Contains("TCP")
                ? FakeRtspServer.Reply(200, headers: ["Session: 12345;timeout=60", "Transport: RTP/AVP/TCP;interleaved=0-1"])
                : FakeRtspServer.Reply(461, "Unsupported Transport"),
            _ => FakeRtspServer.Reply(200),
        };
    });

    private static RtspStep Step(RtspTestResult result, RtspStage stage) => result.Steps.Single(s => s.Stage == stage);

    [Fact]
    public async Task Reports_each_stage_of_a_working_stream_and_plays_nothing()
    {
        await using var camera = Camera();
        var steps = new List<RtspStep>();
        var result = await new RtspTester().RunAsync(Request(camera.Port), steps.Add, Ct);

        Assert.True(result is { TcpConnected: true, EndpointDetected: true, OptionsSucceeded: true, DescribeSucceeded: true, StreamInfoAvailable: true, StreamUnavailable: false, AuthenticationRequired: false });
        Assert.Equal("TestCam/1.0", result.Server);
        Assert.Contains("H265", result.Media[0].Summary);
        Assert.Contains("m=video", result.Sdp);
        Assert.Equal(RtspOutcome.Ok, Step(result, RtspStage.SetupTcp).Outcome);
        Assert.Equal(RtspReason.TransportRefused, Step(result, RtspStage.SetupUdp).Reason);
        Assert.Equal(6, steps.Count);
        var methods = camera.Requests.Select(r => Method(r.Line)).ToList();
        Assert.Contains("TEARDOWN", methods);
        Assert.DoesNotContain("PLAY", methods);
        Assert.Contains(camera.Requests, r => r.Line == $"SETUP rtsp://127.0.0.1:{camera.Port}/stream1/trackID=1 RTSP/1.0");
        Assert.All(camera.Requests, r => Assert.False(r.Headers.ContainsKey("Authorization")));
    }

    [Fact]
    public async Task A_refused_connection_ends_the_test()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var result = await new RtspTester().RunAsync(Request(port), cancellationToken: Ct);

        Assert.False(result.TcpConnected);
        Assert.Equal(RtspReason.ConnectionRefused, Step(result, RtspStage.Tcp).Reason);
        Assert.All(result.Steps.Skip(1), s => Assert.Equal(RtspOutcome.Skipped, s.Outcome));
    }

    [Fact]
    public async Task A_connection_that_does_not_complete_times_out()
    {
        // 192.0.2.0/24 is reserved for documentation: nothing answers there.
        var result = await new RtspTester().RunAsync(Request(554) with { Target = A("192.0.2.1"), Source = null, Timeout = TimeSpan.FromMilliseconds(400) }, cancellationToken: Ct);
        Assert.False(result.TcpConnected);
        Assert.Contains(Step(result, RtspStage.Tcp).Reason, new[] { RtspReason.ConnectionTimedOut, RtspReason.NetworkUnreachable, RtspReason.ConnectionError });
    }

    [Fact]
    public async Task An_open_port_that_does_not_speak_RTSP_is_not_an_endpoint()
    {
        await using var web = new FakeRtspServer((_, _) => "RAW:HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n");
        var result = await new RtspTester().RunAsync(Request(web.Port), cancellationToken: Ct);
        Assert.True(result.TcpConnected);
        Assert.False(result.EndpointDetected);
        Assert.Equal(RtspReason.NotRtsp, Step(result, RtspStage.Options).Reason);
    }

    [Fact]
    public async Task A_silent_service_is_reported_as_no_answer()
    {
        await using var silent = new FakeRtspServer((_, _) => null);
        var result = await new RtspTester().RunAsync(Request(silent.Port) with { Timeout = TimeSpan.FromMilliseconds(300) }, cancellationToken: Ct);
        Assert.True(result.TcpConnected);
        Assert.False(result.EndpointDetected);
        Assert.Equal(RtspReason.NoAnswer, Step(result, RtspStage.Options).Reason);
    }

    [Fact]
    public async Task Successful_OPTIONS_with_a_failing_DESCRIBE_means_no_stream()
    {
        await using var camera = Camera((line, _) => Method(line) == "DESCRIBE" ? FakeRtspServer.Reply(404, "Stream Not Found") : null);
        var result = await new RtspTester().RunAsync(Request(camera.Port), cancellationToken: Ct);
        Assert.True(result.OptionsSucceeded);
        Assert.False(result.DescribeSucceeded);
        Assert.True(result.StreamUnavailable);
        Assert.False(result.StreamInfoAvailable);
        Assert.Equal(404, Step(result, RtspStage.Describe).StatusCode);
    }

    [Theory]
    [InlineData("RAW:RTSP/1.0 abc\r\n\r\n")]
    [InlineData("RAW:RTSP/1.0 200 OK\r\nContent-Length: 999999999\r\n\r\n")]
    [InlineData("RAW:RTSP/1.0 200 OK\r\nContent-Length: 50\r\n\r\nshort")]
    public async Task Malformed_responses_are_handled(string answer)
    {
        await using var camera = Camera((line, _) => Method(line) == "DESCRIBE" ? answer : null);
        var result = await new RtspTester().RunAsync(Request(camera.Port), cancellationToken: Ct);
        Assert.False(result.DescribeSucceeded);
        Assert.Equal(RtspOutcome.Failed, Step(result, RtspStage.Describe).Outcome);
    }

    [Fact]
    public async Task A_response_that_is_not_a_description_is_reported()
    {
        await using var camera = Camera((line, _) => Method(line) == "DESCRIBE" ? FakeRtspServer.Reply(200, body: "hello") : null);
        var result = await new RtspTester().RunAsync(Request(camera.Port), cancellationToken: Ct);
        Assert.True(result.DescribeSucceeded);
        Assert.False(result.StreamInfoAvailable);
        Assert.Equal(RtspReason.NoDescription, Step(result, RtspStage.Description).Reason);
    }

    [Fact]
    public async Task Asks_for_credentials_without_guessing_any()
    {
        await using var camera = Camera((line, _) => Method(line) == "OPTIONS" ? null : FakeRtspServer.Reply(401, "Unauthorized", headers: ["WWW-Authenticate: Digest realm=\"cam\", nonce=\"abc\""]));
        var result = await new RtspTester().RunAsync(Request(camera.Port), cancellationToken: Ct);
        Assert.True(result.AuthenticationRequired);
        Assert.Equal("Digest", result.AuthenticationScheme);
        Assert.Equal(RtspOutcome.AuthenticationRequired, Step(result, RtspStage.Describe).Outcome);
        Assert.Equal(RtspReason.CredentialsNeeded, Step(result, RtspStage.Describe).Reason);
        Assert.False(result.StreamUnavailable);
        Assert.Single(camera.Requests, r => Method(r.Line) == "DESCRIBE");
    }

    private static string? RequireDigest(string line, IReadOnlyDictionary<string, string> headers, string password)
    {
        if (Method(line) == "OPTIONS")
        {
            return null;
        }

        var challenge = FakeRtspServer.Reply(401, "Unauthorized", headers: ["WWW-Authenticate: Digest realm=\"cam\", nonce=\"abc\""]);
        if (!headers.TryGetValue("Authorization", out var given))
        {
            return challenge;
        }

        var parts = line.Split(' ');
#pragma warning disable CA5351
        static string Hash(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
#pragma warning restore CA5351
        var expected = Hash($"{Hash($"admin:cam:{password}")}:abc:{Hash($"{parts[0]}:{parts[1]}")}");
        return given.Contains($"response=\"{expected}\"") ? null : challenge;
    }

    [Fact]
    public async Task Digest_authentication_succeeds_and_the_password_is_never_sent_or_logged()
    {
        await using var camera = Camera((line, headers) => RequireDigest(line, headers, "Secret77"));
        var log = new MemoryLog();
        var result = await new RtspTester(log).RunAsync(Request(camera.Port, new DeviceCredential("admin", "Secret77")), cancellationToken: Ct);

        Assert.True(result is { AuthenticationRequired: true, CredentialsAccepted: true, DescribeSucceeded: true });
        Assert.Equal(RtspOutcome.Ok, Step(result, RtspStage.SetupTcp).Outcome);
        Assert.DoesNotContain("Secret77", string.Join('\n', camera.Requests.Select(r => r.Line + string.Join(' ', r.Headers.Values))));
        Assert.DoesNotContain("Secret77", log.Text + System.Text.Json.JsonSerializer.Serialize(result, Core.Persistence.JsonDefaults.Options));
    }

    [Fact]
    public async Task A_rejected_password_is_tried_only_once()
    {
        await using var camera = Camera((line, headers) => RequireDigest(line, headers, "other"));
        var result = await new RtspTester().RunAsync(Request(camera.Port, new DeviceCredential("admin", "wrong")), cancellationToken: Ct);
        Assert.False(result.CredentialsAccepted);
        Assert.Equal(RtspReason.CredentialsRejected, Step(result, RtspStage.Describe).Reason);
        Assert.Equal(2, camera.Requests.Count(r => Method(r.Line) == "DESCRIBE"));
    }

    [Fact]
    public async Task A_new_nonce_after_an_accepted_password_is_answered_once_more()
    {
        await using var camera = Camera((line, headers) =>
        {
            var nonce = Method(line) == "OPTIONS" ? "first" : "second";
            return headers.TryGetValue("Authorization", out var given) && given.Contains($"nonce=\"{nonce}\"")
                ? null
                : FakeRtspServer.Reply(401, "Unauthorized", headers: [$"WWW-Authenticate: Digest realm=\"cam\", nonce=\"{nonce}\""]);
        });
        var result = await new RtspTester().RunAsync(Request(camera.Port, new DeviceCredential("admin", "pw")), cancellationToken: Ct);
        Assert.True(result.DescribeSucceeded);
        Assert.Equal(2, camera.Requests.Count(r => Method(r.Line) == "DESCRIBE"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Basic_authentication_needs_consent(bool allowed)
    {
        await using var camera = Camera((line, headers) => Method(line) != "OPTIONS" && !headers.ContainsKey("Authorization")
            ? FakeRtspServer.Reply(401, "Unauthorized", headers: ["WWW-Authenticate: Basic realm=\"cam\""])
            : null);
        var result = await new RtspTester().RunAsync(Request(camera.Port, new DeviceCredential("admin", "pw"), allowed), cancellationToken: Ct);
        Assert.Equal(allowed, result.DescribeSucceeded);
        Assert.Equal(allowed, camera.Requests.Any(r => r.Headers.ContainsKey("Authorization")));
        if (!allowed)
        {
            Assert.Equal(RtspReason.BasicNotAllowed, Step(result, RtspStage.Describe).Reason);
        }
    }

    [Fact]
    public async Task Credentials_do_not_follow_a_description_to_another_host_and_redirects_are_not_followed()
    {
        var foreign = Samples.Sdp.Replace("a=control:trackID=1", "a=control:rtsp://192.0.2.5:554/trackID=1");
        await using var camera = Camera((line, _) => Method(line) == "DESCRIBE" ? FakeRtspServer.Reply(200, body: foreign) : null);
        var result = await new RtspTester().RunAsync(Request(camera.Port, new DeviceCredential("a", "b")), cancellationToken: Ct);
        Assert.Equal(RtspReason.ForeignControlAddress, Step(result, RtspStage.SetupTcp).Reason);
        Assert.DoesNotContain(camera.Requests, r => Method(r.Line) == "SETUP");

        await using var moved = Camera((line, _) => Method(line) == "DESCRIBE" ? FakeRtspServer.Reply(302, "Moved", headers: ["Location: rtsp://u:p@192.0.2.9/x"]) : null);
        var redirected = await new RtspTester().RunAsync(Request(moved.Port), cancellationToken: Ct);
        var step = Step(redirected, RtspStage.Describe);
        Assert.Equal(RtspReason.Redirected, step.Reason);
        Assert.DoesNotContain("u:p@", step.Detail);
    }

    [Fact]
    public async Task Can_be_cancelled()
    {
        await using var silent = new FakeRtspServer((_, _) => null);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = new RtspTester().RunAsync(Request(silent.Port) with { Timeout = TimeSpan.FromSeconds(60) }, cancellationToken: cancel.Token);
        await Ip.Until(() => !silent.Requests.IsEmpty);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }
}

public sealed class MemoryLog : Core.Logging.IAppLog
{
    private readonly StringBuilder _text = new();

    public string Text
    {
        get
        {
            lock (_text)
            {
                return _text.ToString();
            }
        }
    }

    public void Write(Core.Logging.LogLevel level, string message, Exception? exception = null, params (string Key, object? Value)[] properties)
    {
        lock (_text)
        {
            _text.AppendLine($"{level} {message} {string.Join(' ', properties.Select(p => $"{p.Key}={p.Value}"))} {exception}");
        }
    }
}

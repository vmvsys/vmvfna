using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;
using Lextm.SharpSnmpLib.Security;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>
/// The SNMP client against implementations written by others: an agent built on the SharpSnmpLib library (used only
/// here), and the net-snmp daemon where one is installed.
/// </summary>
public class SnmpInteropTests
{
    private const string AuthPassword = "authentication-secret";
    private const string PrivPassword = "privacy-secret";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SnmpRequestOptions Local(int port) => new()
    {
        Target = Ipv4Address.Parse("127.0.0.1"),
        Port = port,
        Timeout = TimeSpan.FromSeconds(3),
    };

    public static TheoryData<SnmpAuthProtocol, SnmpPrivProtocol> Combinations()
    {
        var data = new TheoryData<SnmpAuthProtocol, SnmpPrivProtocol>();
        foreach (var auth in new[] { SnmpAuthProtocol.Md5, SnmpAuthProtocol.Sha1, SnmpAuthProtocol.Sha256, SnmpAuthProtocol.Sha384, SnmpAuthProtocol.Sha512 })
        {
            data.Add(auth, SnmpPrivProtocol.None);
            data.Add(auth, SnmpPrivProtocol.Des);
            data.Add(auth, SnmpPrivProtocol.Aes128);
            // AES-192 and AES-256 are not standardised. Where the hash is shorter than the key, the library extends
            // it the way of draft-reeder (as Cisco does); with SHA-256 and longer no extension is needed.
            var shortHash = auth is SnmpAuthProtocol.Md5 or SnmpAuthProtocol.Sha1;
            data.Add(auth, shortHash ? SnmpPrivProtocol.Aes192Cisco : SnmpPrivProtocol.Aes192);

            // Where 32 bytes are needed from MD5 (AES-256, Triple DES), the library's key differs after 24 bytes from
            // the draft's formula, which it follows in the other combinations; those two pairs are therefore not
            // compared (see docs/en/snmp.md).
            if (auth != SnmpAuthProtocol.Md5)
            {
                data.Add(auth, shortHash ? SnmpPrivProtocol.Aes256Cisco : SnmpPrivProtocol.Aes256);
                data.Add(auth, SnmpPrivProtocol.TripleDes);
            }
        }

        data.Add(SnmpAuthProtocol.None, SnmpPrivProtocol.None);
        return data;
    }

    [Theory]
    [MemberData(nameof(Combinations))]
    public async Task Version_3_agrees_with_another_implementation(SnmpAuthProtocol auth, SnmpPrivProtocol priv)
    {
        await using var agent = new LibraryAgent(auth, priv);
        var credential = new SnmpCredential
        {
            Version = SnmpVersion.V3,
            UserName = "engineer",
            Auth = auth,
            AuthPassword = AuthPassword,
            Priv = priv,
            PrivPassword = PrivPassword,
        };

        var result = await new SnmpClient().ReadSystemAsync(Local(agent.Port), credential, Ct);

        Assert.Null(agent.Problem);
        Assert.Equal(SnmpFailure.None, result.Failure);
        Assert.Equal("Library switch", result.System!.Description);
        Assert.Equal("1.3.6.1.4.1.8072.3.2.10", result.System.ObjectId);
        Assert.Equal(TimeSpan.FromSeconds(1234), result.System.UpTime);
        Assert.Equal(26, result.System.Interfaces);
    }

    /// <summary>An SNMPv3 agent whose encoding, signing and encryption come from the library.</summary>
    private sealed class LibraryAgent : IAsyncDisposable
    {
        private static readonly OctetString EngineId = new([0x80, 0x00, 0x1F, 0x88, 0x04, 0x74, 0x65, 0x73, 0x74]);

        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stop = new();
        private readonly IPrivacyProvider _privacy;
        private readonly Task _serving;

        public LibraryAgent(SnmpAuthProtocol auth, SnmpPrivProtocol priv)
        {
            IAuthenticationProvider authentication = auth switch
            {
#pragma warning disable CS0618 // MD5, SHA-1 and DES are what old devices speak.
                SnmpAuthProtocol.Md5 => new MD5AuthenticationProvider(new OctetString(AuthPassword)),
                SnmpAuthProtocol.Sha1 => new SHA1AuthenticationProvider(new OctetString(AuthPassword)),
                SnmpAuthProtocol.Sha256 => new SHA256AuthenticationProvider(new OctetString(AuthPassword)),
                SnmpAuthProtocol.Sha384 => new SHA384AuthenticationProvider(new OctetString(AuthPassword)),
                SnmpAuthProtocol.Sha512 => new SHA512AuthenticationProvider(new OctetString(AuthPassword)),
                _ => DefaultAuthenticationProvider.Instance,
            };
            _privacy = priv switch
            {
                SnmpPrivProtocol.Des => new DESPrivacyProvider(new OctetString(PrivPassword), authentication),
                SnmpPrivProtocol.Aes128 => new AESPrivacyProvider(new OctetString(PrivPassword), authentication),
                SnmpPrivProtocol.Aes192 or SnmpPrivProtocol.Aes192Cisco => new AES192PrivacyProvider(new OctetString(PrivPassword), authentication),
                SnmpPrivProtocol.Aes256 or SnmpPrivProtocol.Aes256Cisco => new AES256PrivacyProvider(new OctetString(PrivPassword), authentication),
                SnmpPrivProtocol.TripleDes => new TripleDESPrivacyProvider(new OctetString(PrivPassword), authentication),
                _ => new DefaultPrivacyProvider(authentication),
#pragma warning restore CS0618
            };
            Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
            _serving = ServeAsync();
        }

        public int Port { get; }

        public string? Problem { get; private set; }

        private async Task ServeAsync()
        {
            var registry = new UserRegistry();
            registry.Add(new OctetString("engineer"), _privacy);
            try
            {
                while (true)
                {
                    var request = await _udp.ReceiveAsync(_stop.Token);
                    var probe = SnmpV3Message.Parse(request.Buffer);
                    byte[] answer;
                    if (probe.EngineId.Length == 0)
                    {
                        answer = new ReportMessage(
                            VersionCode.V3,
                            new Header(new Integer32(probe.MessageId), new Integer32(65507), 0),
                            new SecurityParameters(EngineId, new Integer32(3), new Integer32(500), OctetString.Empty, OctetString.Empty, OctetString.Empty),
                            new Scope(EngineId, OctetString.Empty, new ReportPdu(0, ErrorCode.NoError, 0, [new Variable(new ObjectIdentifier("1.3.6.1.6.3.15.1.1.4.0"), new Counter32(1))])),
                            DefaultPrivacyProvider.DefaultPair,
                            null).ToBytes();
                    }
                    else
                    {
                        var parsed = MessageFactory.ParseMessages(request.Buffer, registry)[0];
                        var variables = parsed.Pdu().Variables.Select(v => new Variable(v.Id, Value(v.Id.ToString()))).ToList();
                        if (variables.Count == 0)
                        {
                            Problem = $"The library could not read the request ({parsed.GetType().Name}).";
                        }

                        answer = new ResponseMessage(
                            VersionCode.V3,
                            new Header(new Integer32(parsed.MessageId()), new Integer32(65507), _privacy.ToSecurityLevel()),
                            new SecurityParameters(EngineId, new Integer32(3), new Integer32(500), new OctetString("engineer"), _privacy.AuthenticationProvider.CleanDigest, _privacy.Salt),
                            new Scope(EngineId, OctetString.Empty, new ResponsePdu(parsed.RequestId(), ErrorCode.NoError, 0, variables)),
                            _privacy,
                            true,
                            null).ToBytes();
                    }

                    await _udp.SendAsync(answer, request.RemoteEndPoint, _stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
            catch (Exception ex)
            {
                Problem = ex.ToString();
            }
        }

        private static ISnmpData Value(string oid) => oid.TrimStart('.') switch
        {
            SnmpSystemReader.Description => new OctetString("Library switch"),
            SnmpSystemReader.ObjectId => new ObjectIdentifier("1.3.6.1.4.1.8072.3.2.10"),
            SnmpSystemReader.UpTime => new TimeTicks(123400),
            SnmpSystemReader.InterfaceCount => new Integer32(26),
            _ => new NoSuchObject(),
        };

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _serving;
            _udp.Dispose();
            _stop.Dispose();
        }
    }

    // net-snmp: run with FNA_SNMPD set to the path of snmpd (macOS and Linux ship or package it).

    [Theory]
    [InlineData(SnmpAuthProtocol.None, SnmpPrivProtocol.None, "plain")]
    [InlineData(SnmpAuthProtocol.Md5, SnmpPrivProtocol.None, "md5only")]
    [InlineData(SnmpAuthProtocol.Md5, SnmpPrivProtocol.Des, "md5des")]
    [InlineData(SnmpAuthProtocol.Sha1, SnmpPrivProtocol.Aes128, "shaaes")]
    [InlineData(SnmpAuthProtocol.Md5, SnmpPrivProtocol.Aes128, "md5aes")]
    [InlineData(SnmpAuthProtocol.Sha1, SnmpPrivProtocol.Des, "shades")]
    public async Task Version_3_works_with_net_snmp(SnmpAuthProtocol auth, SnmpPrivProtocol priv, string user)
    {
        await using var agent = await NetSnmpAgent.StartAsync();
        var credential = new SnmpCredential { Version = SnmpVersion.V3, UserName = user, Auth = auth, AuthPassword = AuthPassword, Priv = priv, PrivPassword = PrivPassword };

        var result = await new SnmpClient().ReadSystemAsync(Local(agent.Port), credential, Ct);

        Assert.True(result.Failure == SnmpFailure.None, $"{result.Failure} {result.Detail}");
        Assert.Equal("Interop contact", result.System!.Contact);
        Assert.Equal("Interop location", result.System.Location);
        Assert.NotNull(result.System.Description);
        Assert.NotNull(result.System.UpTime);
        Assert.True(result.System.Interfaces > 0);
    }

    // Which community a daemon accepts is its own policy (the one macOS ships answers any), so a refused community
    // is tested against the simulated agent.
    [Fact]
    public async Task Version_2c_and_refusals_work_with_net_snmp()
    {
        await using var agent = await NetSnmpAgent.StartAsync();
        var client = new SnmpClient();

        var read = await client.ReadSystemAsync(Local(agent.Port), new SnmpCredential { Community = "interop-community" }, Ct);
        var user = new SnmpCredential { Version = SnmpVersion.V3, UserName = "shaaes", Auth = SnmpAuthProtocol.Sha1, AuthPassword = AuthPassword, Priv = SnmpPrivProtocol.Aes128, PrivPassword = PrivPassword };
        var wrongPassword = await client.ReadSystemAsync(Local(agent.Port), new SnmpCredential { Version = SnmpVersion.V3, UserName = "shaaes", Auth = SnmpAuthProtocol.Sha1, AuthPassword = "wrong-password", Priv = SnmpPrivProtocol.Aes128, PrivPassword = PrivPassword }, Ct);
        var unknownUser = await client.ReadSystemAsync(Local(agent.Port), new SnmpCredential { Version = SnmpVersion.V3, UserName = "nobody-here", Auth = user.Auth, AuthPassword = AuthPassword }, Ct);
        var wrongPrivacy = await client.ReadSystemAsync(Local(agent.Port) with { Timeout = TimeSpan.FromMilliseconds(500) }, new SnmpCredential { Version = SnmpVersion.V3, UserName = "shaaes", Auth = user.Auth, AuthPassword = AuthPassword, Priv = SnmpPrivProtocol.Aes128, PrivPassword = "wrong-password" }, Ct);

        Assert.Equal(SnmpFailure.None, read.Failure);
        Assert.Equal("Interop contact", read.System!.Contact);
        Assert.Equal(SnmpFailure.WrongAuthentication, wrongPassword.Failure);
        Assert.Equal(SnmpFailure.UnknownUser, unknownUser.Failure);
        Assert.Contains(wrongPrivacy.Failure, new[] { SnmpFailure.DecryptionFailed, SnmpFailure.NoAnswer });
    }

    internal sealed class NetSnmpAgent : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly string _folder;

        private NetSnmpAgent(Process process, string folder, int port)
        {
            _process = process;
            _folder = folder;
            Port = port;
        }

        public int Port { get; }

        public static async Task<NetSnmpAgent> StartAsync()
        {
            var daemon = Environment.GetEnvironmentVariable("FNA_SNMPD");
            Assert.SkipWhen(string.IsNullOrEmpty(daemon), "Set FNA_SNMPD to the path of the net-snmp daemon.");
            var folder = Directory.CreateTempSubdirectory("fna-snmpd-").FullName;
            int port;
            using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
            }

            var lines = new List<string>
            {
                "rocommunity interop-community 127.0.0.1",
                "sysContact Interop contact",
                "sysLocation Interop location",
                $"createUser plain",
                $"createUser md5only MD5 {AuthPassword}",
                $"createUser md5des MD5 {AuthPassword} DES {PrivPassword}",
                $"createUser md5aes MD5 {AuthPassword} AES {PrivPassword}",
                $"createUser shades SHA {AuthPassword} DES {PrivPassword}",
                $"createUser shaaes SHA {AuthPassword} AES {PrivPassword}",
                $"createUser onepassword SHA {AuthPassword} AES {AuthPassword}",
                "rouser plain noauth",
                "rouser md5only auth",
                "rouser md5des priv",
                "rouser md5aes priv",
                "rouser shades priv",
                "rouser shaaes priv",
                "rouser onepassword priv",
            };
            var configuration = Path.Combine(folder, "snmpd.conf");
            await File.WriteAllLinesAsync(configuration, lines, Ct);
            var start = new ProcessStartInfo(daemon!, ["-f", "-Lo", "-C", "-c", configuration, "-p", Path.Combine(folder, "pid"), $"udp:127.0.0.1:{port}"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["SNMP_PERSISTENT_DIR"] = folder;
            var process = Process.Start(start)!;
            var agent = new NetSnmpAgent(process, folder, port);

            // Ready once it answers.
            var client = new SnmpClient();
            for (var attempt = 0; attempt < 50 && !process.HasExited; attempt++)
            {
                var answer = await client.GetAsync(Local(port) with { Timeout = TimeSpan.FromMilliseconds(200), Retries = 0 }, new SnmpCredential { Community = "interop-community" }, [SnmpSystemReader.UpTime], Ct);
                if (answer.IsSuccess)
                {
                    return agent;
                }

                await Task.Delay(100, Ct);
            }

            var output = process.HasExited ? await process.StandardOutput.ReadToEndAsync(Ct) + await process.StandardError.ReadToEndAsync(Ct) : "no answer";
            await agent.DisposeAsync();
            throw new InvalidOperationException($"snmpd did not start: {output}");
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited)
            {
                _process.Kill();
                await _process.WaitForExitAsync();
            }

            _process.Dispose();
            Directory.Delete(_folder, recursive: true);
        }
    }
}

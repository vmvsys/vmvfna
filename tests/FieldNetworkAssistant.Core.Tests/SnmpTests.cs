using System.Net;
using System.Net.Sockets;
using System.Text;
using FieldNetworkAssistant.Core.Logging;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Tests;

public class SnmpEncodingTests
{
    [Theory]
    [InlineData(SnmpAuthProtocol.Md5, "526f5eed9fcce26f8964c2930787d82b")]
    [InlineData(SnmpAuthProtocol.Sha1, "6695febc9288e36282235fc7151f128497b38f3f")]
    public void Key_localization_matches_the_examples_of_RFC_3414(SnmpAuthProtocol protocol, string expected)
    {
        var engine = new byte[12];
        engine[11] = 2;

        var key = SnmpSecurity.LocalizeKey(protocol, "maplesyrup", engine);

        Assert.Equal(expected, Convert.ToHexString(key).ToLowerInvariant());
    }

    [Theory]
    [InlineData(SnmpPrivProtocol.Des)]
    [InlineData(SnmpPrivProtocol.Aes128)]
    public void Encrypted_data_comes_back_for_every_length(SnmpPrivProtocol protocol)
    {
        var key = SnmpSecurity.LocalizeKey(SnmpAuthProtocol.Sha1, "privacy-secret", [1, 2, 3, 4, 5]);
        for (var length = 1; length <= 40; length++)
        {
            var data = Enumerable.Range(0, length).Select(i => (byte)(i * 7)).ToArray();

            var (encrypted, salt) = SnmpSecurity.Encrypt(protocol, key, 3, 100, length, data);
            var decrypted = SnmpSecurity.Decrypt(protocol, key, 3, 100, salt, encrypted);

            if (length > 4)
            {
                Assert.NotEqual(data, encrypted.Take(length).ToArray());
            }

            Assert.Equal(data, decrypted.Take(length).ToArray());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(-1)]
    [InlineData(-128)]
    [InlineData(-129)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public void Integers_are_encoded_and_read(long value) => Assert.Equal(value, new BerReader(Ber.Integer(value)).Integer());

    [Theory]
    [InlineData("1.3.6.1.2.1.1.1.0")]
    [InlineData("1.3.6.1.4.1.4294967295.0.127.128.16384")]
    [InlineData("2.100.3")]
    [InlineData("0.39")]
    public void Object_identifiers_are_encoded_and_read(string oid) => Assert.Equal(oid, new BerReader(Ber.Oid(oid)).Oid());

    [Fact]
    public void Damaged_messages_are_refused_without_other_errors()
    {
        var pdu = SnmpPdu.Get(5, SnmpSystemReader.Oids);
        var v2c = new SnmpCommunityMessage(1, "c"u8.ToArray(), pdu).Encode();
        var v3 = new SnmpV3Message { MessageId = 1, Flags = SnmpV3Message.AuthFlag, EngineId = [1, 2, 3, 4, 5], UserName = "u"u8.ToArray(), Data = SnmpV3Message.ScopedData([1], [], pdu) }
            .Encode(SnmpAuthProtocol.Sha1, new byte[20]);
        var random = new Random(20261129);
        var attempts = 0;
        foreach (var original in new[] { v2c, v3 })
        {
            var samples = Enumerable.Range(0, original.Length).Select(length => original[..length])
                .Concat(Enumerable.Range(0, 20000).Select(_ =>
                {
                    var copy = original.ToArray();
                    for (var changes = random.Next(1, 6); changes > 0; changes--)
                    {
                        copy[random.Next(copy.Length)] = (byte)random.Next(256);
                    }

                    return copy;
                }));
            foreach (var sample in samples)
            {
                attempts++;
                try
                {
                    var read = original == v2c
                        ? SnmpCommunityMessage.Parse(sample).Pdu
                        : SnmpV3Message.ReadScopedData(SnmpV3Message.Parse(sample).Data);
                    SnmpSystemReader.Parse(read.Bindings);
                }
                catch (SnmpFormatException)
                {
                    // The only expected way to fail.
                }
            }
        }

        Assert.True(attempts > 40000);
    }

    [Fact]
    public void Text_from_a_device_is_cleaned()
    {
        var binding = new SnmpVarBind(SnmpSystemReader.Description, BerTag.OctetString, Encoding.UTF8.GetBytes("Line one\r\n\u001b[31mtwo\0" + new string('x', 5000)));

        Assert.StartsWith("Line one [31mtwox", binding.Text);
        Assert.True(binding.Text!.Length <= 1024);
    }

    [Fact]
    public void Credentials_are_checked_and_never_printed()
    {
        Assert.NotNull(new SnmpCredential().Problem());
        Assert.Null(new SnmpCredential { Community = "x" }.Problem());
        Assert.NotNull(new SnmpCredential { Version = SnmpVersion.V3 }.Problem());
        Assert.Null(new SnmpCredential { Version = SnmpVersion.V3, UserName = "u" }.Problem());
        Assert.NotNull(new SnmpCredential { Version = SnmpVersion.V3, UserName = "u", Priv = SnmpPrivProtocol.Aes128, PrivPassword = "12345678" }.Problem());
        Assert.NotNull(new SnmpCredential { Version = SnmpVersion.V3, UserName = "u", Auth = SnmpAuthProtocol.Sha1, AuthPassword = "short" }.Problem());
        Assert.DoesNotContain("secret", new SnmpCredential { Community = "secret", AuthPassword = "secret", PrivPassword = "secret" }.ToString());
    }
}

public class SnmpClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class MemoryLog : IAppLog
    {
        private readonly StringBuilder _text = new();

        public string Text => _text.ToString();

        public void Write(LogLevel level, string message, Exception? exception = null, params (string Key, object? Value)[] properties) =>
            _text.AppendLine($"{message} {exception} {string.Join(' ', properties.Select(p => $"{p.Key}={p.Value}"))}");
    }

    private static SnmpRequestOptions Options(int port) => new()
    {
        Target = Ipv4Address.Parse("127.0.0.1"),
        Source = Ipv4Address.Parse("127.0.0.1"),
        Port = port,
        Timeout = TimeSpan.FromMilliseconds(600),
    };

    [Fact]
    public async Task Reads_the_system_group_with_a_community()
    {
        await using var agent = new FakeSnmpAgent();

        var result = await new SnmpClient().ReadSystemAsync(Options(agent.Port), FakeSnmpAgent.CommunityCredential, Ct);

        Assert.Equal(SnmpFailure.None, result.Failure);
        var system = result.System!;
        Assert.Equal("Lab Catalyst Switch Software, Version 15.2", system.Description);
        Assert.Equal("1.3.6.1.4.1.9.1.600", system.ObjectId);
        Assert.Equal(TimeSpan.FromMilliseconds(uint.MaxValue * 10d), system.UpTime);
        Assert.Equal("sw-lab-1", system.Name);
        Assert.Equal("Стойка 2", system.Location);
        Assert.Null(system.Contact);
        Assert.Equal(2, system.Services);
        Assert.Equal(28, system.Interfaces);

        // Only reading requests exist.
        Assert.Equal(BerTag.GetRequest, SnmpCommunityMessage.Parse(Assert.Single(agent.Requests)).Pdu.Type);
    }

    [Fact]
    public async Task A_wrong_community_gets_silence_and_no_other_value_is_tried()
    {
        await using var agent = new FakeSnmpAgent();

        var result = await new SnmpClient().ReadSystemAsync(Options(agent.Port), new SnmpCredential { Community = "wrong" }, Ct);

        Assert.Equal(SnmpFailure.NoAnswer, result.Failure);
        Assert.Equal(2, agent.Requests.Count);
        Assert.All(agent.Requests, r => Assert.Equal("wrong", Encoding.UTF8.GetString(SnmpCommunityMessage.Parse(r).Community)));
    }

    [Theory]
    [InlineData(SnmpAuthProtocol.None, SnmpPrivProtocol.None)]
    [InlineData(SnmpAuthProtocol.Sha1, SnmpPrivProtocol.None)]
    [InlineData(SnmpAuthProtocol.Sha256, SnmpPrivProtocol.Aes128)]
    [InlineData(SnmpAuthProtocol.Md5, SnmpPrivProtocol.Des)]
    public async Task Version_3_discovers_the_engine_and_protects_the_request(SnmpAuthProtocol auth, SnmpPrivProtocol priv)
    {
        await using var agent = new FakeSnmpAgent { Auth = auth, Priv = priv };

        var result = await new SnmpClient().ReadSystemAsync(Options(agent.Port), agent.UserCredential(), Ct);

        Assert.Equal(SnmpFailure.None, result.Failure);
        Assert.Equal("sw-lab-1", result.System!.Name);
        Assert.Equal(2, agent.Requests.Count);
        var sent = agent.Requests.Select(r => Encoding.Latin1.GetString(r)).ToList();
        Assert.All(sent, r => Assert.DoesNotContain(FakeSnmpAgent.AuthPassword, r));
        Assert.All(sent, r => Assert.DoesNotContain(FakeSnmpAgent.PrivPassword, r));
        Assert.DoesNotContain(FakeSnmpAgent.UserName, sent[0]);
        var request = SnmpV3Message.Parse(agent.Requests.Last());
        Assert.Equal(auth != SnmpAuthProtocol.None, request.IsAuthenticated);
        Assert.Equal(priv != SnmpPrivProtocol.None, request.IsEncrypted);
    }

    [Fact]
    public async Task A_wrong_password_is_sent_once()
    {
        await using var agent = new FakeSnmpAgent();

        var result = await new SnmpClient().ReadSystemAsync(Options(agent.Port), agent.UserCredential("another-password"), Ct);

        Assert.Equal(SnmpFailure.WrongAuthentication, result.Failure);
        Assert.Equal(2, agent.Requests.Count);
    }

    [Fact]
    public async Task An_unknown_user_is_reported()
    {
        await using var agent = new FakeSnmpAgent();
        var credential = new SnmpCredential { Version = SnmpVersion.V3, UserName = "somebody" };

        var result = await new SnmpClient().ReadSystemAsync(Options(agent.Port), credential, Ct);

        Assert.Equal(SnmpFailure.UnknownUser, result.Failure);
    }

    [Fact]
    public async Task A_signed_clock_correction_is_followed_once()
    {
        await using var agent = new FakeSnmpAgent { Behaviour = SnmpAgentBehaviour.ClockMoved };

        var result = await new SnmpClient().ReadSystemAsync(Options(agent.Port), agent.UserCredential(), Ct);

        Assert.Equal(SnmpFailure.None, result.Failure);
        Assert.Equal(3, agent.Requests.Count);
        var last = SnmpV3Message.Parse(agent.Requests.Last());
        Assert.Equal((8, 50), (last.Boots, last.Time));
    }

    [Fact]
    public async Task Unsigned_data_is_not_accepted_when_authentication_was_asked_for()
    {
        await using var agent = new FakeSnmpAgent { Behaviour = SnmpAgentBehaviour.UnsignedResponse };

        var result = await new SnmpClient().ReadSystemAsync(Options(agent.Port), agent.UserCredential(), Ct);

        Assert.Equal(SnmpFailure.Untrusted, result.Failure);
        Assert.Null(result.System);
    }

    [Theory]
    [InlineData(SnmpAgentBehaviour.Silent, SnmpFailure.NoAnswer)]
    [InlineData(SnmpAgentBehaviour.Garbage, SnmpFailure.InvalidResponse)]
    [InlineData(SnmpAgentBehaviour.ErrorStatus, SnmpFailure.Refused)]
    public async Task Problems_are_told_apart(SnmpAgentBehaviour behaviour, SnmpFailure expected)
    {
        await using var agent = new FakeSnmpAgent { Behaviour = behaviour };

        var community = await new SnmpClient().ReadSystemAsync(Options(agent.Port), FakeSnmpAgent.CommunityCredential, Ct);

        Assert.Equal(expected, community.Failure);
    }

    [Fact]
    public async Task A_closed_port_is_reported()
    {
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        }

        var result = await new SnmpClient().ReadSystemAsync(Options(port), FakeSnmpAgent.CommunityCredential, Ct);

        Assert.Contains(result.Failure, new[] { SnmpFailure.PortUnreachable, SnmpFailure.NoAnswer });
    }

    [Fact]
    public async Task Secrets_do_not_reach_the_log_and_the_request_can_be_cancelled()
    {
        await using var agent = new FakeSnmpAgent();
        var log = new MemoryLog();
        var client = new SnmpClient(log);
        await client.ReadSystemAsync(Options(agent.Port), FakeSnmpAgent.CommunityCredential, Ct);
        await client.ReadSystemAsync(Options(agent.Port), agent.UserCredential(), Ct);
        agent.Behaviour = SnmpAgentBehaviour.Silent;
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadSystemAsync(Options(agent.Port) with { Timeout = TimeSpan.FromSeconds(30) }, FakeSnmpAgent.CommunityCredential, stop.Token));

        var text = log.Text;
        Assert.Contains("SNMP request finished", text);
        Assert.DoesNotContain(FakeSnmpAgent.Community, text);
        Assert.DoesNotContain(FakeSnmpAgent.AuthPassword, text);
        Assert.DoesNotContain(FakeSnmpAgent.PrivPassword, text);
    }

    [Fact]
    public async Task An_unusable_credential_sends_nothing()
    {
        await using var agent = new FakeSnmpAgent();

        await Assert.ThrowsAsync<ArgumentException>(() => new SnmpClient().ReadSystemAsync(Options(agent.Port), new SnmpCredential(), Ct));

        Assert.Empty(agent.Requests);
    }
}

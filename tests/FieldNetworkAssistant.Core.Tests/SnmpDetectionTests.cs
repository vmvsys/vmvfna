using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;
using static FieldNetworkAssistant.Core.Tests.SnmpInteropTests;

namespace FieldNetworkAssistant.Core.Tests;

/// <summary>Finding an agent and the algorithms of a user, against the net-snmp daemon where one is installed.</summary>
public class SnmpDetectionTests
{
    private const string AuthPassword = "authentication-secret";
    private const string PrivPassword = "privacy-secret";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SnmpRequestOptions Local(int port) => new()
    {
        Target = Ipv4Address.Parse("127.0.0.1"),
        Port = port,
        Timeout = TimeSpan.FromMilliseconds(700),
    };

    [Fact]
    public async Task An_agent_is_found_without_any_credential()
    {
        await using var agent = await NetSnmpAgent.StartAsync();

        var (engine, failure) = await new SnmpClient().DiscoverAsync(Local(agent.Port), Ct);

        Assert.Equal(SnmpFailure.None, failure);
        Assert.NotNull(engine);
        Assert.InRange(engine.Id.Length, 10, 64);
    }

    [Fact]
    public async Task Silence_is_not_an_agent()
    {
        using var closed = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var port = ((System.Net.IPEndPoint)closed.Client.LocalEndPoint!).Port;

        var (engine, failure) = await new SnmpClient().DiscoverAsync(Local(port) with { Retries = 0 }, Ct);
        var detection = await new SnmpClient().DetectAsync(Local(port) with { Retries = 0 }, "engineer", AuthPassword, string.Empty, cancellationToken: Ct);

        Assert.Null(engine);
        Assert.Equal(SnmpFailure.NoAnswer, failure);
        Assert.Equal((SnmpFailure.NoAnswer, 1), (detection.Failure, detection.Requests));
    }

    [Theory]
    [InlineData("md5only", SnmpAuthProtocol.Md5, SnmpPrivProtocol.None)]
    [InlineData("md5des", SnmpAuthProtocol.Md5, SnmpPrivProtocol.Des)]
    [InlineData("md5aes", SnmpAuthProtocol.Md5, SnmpPrivProtocol.Aes128)]
    [InlineData("shades", SnmpAuthProtocol.Sha1, SnmpPrivProtocol.Des)]
    [InlineData("shaaes", SnmpAuthProtocol.Sha1, SnmpPrivProtocol.Aes128)]
    public async Task The_algorithms_of_a_user_are_found(string user, SnmpAuthProtocol auth, SnmpPrivProtocol priv)
    {
        await using var agent = await NetSnmpAgent.StartAsync();

        var found = await new SnmpClient().DetectAsync(Local(agent.Port), user, AuthPassword, PrivPassword, cancellationToken: Ct);

        Assert.True(found.Failure == SnmpFailure.None, $"{found.Failure} after {found.Requests}");
        Assert.Equal((auth, priv), (found.Credential!.Auth, found.Credential.Priv));
        Assert.False(found.Unencrypted);
    }

    [Fact]
    public async Task One_password_for_both_needs_to_be_typed_once()
    {
        await using var agent = await NetSnmpAgent.StartAsync();

        var found = await new SnmpClient().DetectAsync(Local(agent.Port), "onepassword", AuthPassword, string.Empty, cancellationToken: Ct);

        Assert.Equal((SnmpAuthProtocol.Sha1, SnmpPrivProtocol.Aes128), (found.Credential!.Auth, found.Credential.Priv));
        Assert.Equal(AuthPassword, found.Credential.PrivPassword);
        Assert.InRange(found.Requests, 1, 4);
    }

    [Fact]
    public async Task Wrong_names_and_passwords_are_told_apart()
    {
        await using var agent = await NetSnmpAgent.StartAsync();
        var client = new SnmpClient();

        var nobody = await client.DetectAsync(Local(agent.Port), "nobody-here", AuthPassword, PrivPassword, cancellationToken: Ct);
        var password = await client.DetectAsync(Local(agent.Port), "shaaes", "not-the-password", PrivPassword, cancellationToken: Ct);
        var privacy = await client.DetectAsync(Local(agent.Port) with { Retries = 0 }, "shaaes", AuthPassword, "not-the-privacy-one", cancellationToken: Ct);

        Assert.Equal(SnmpFailure.UnknownUser, nobody.Failure);
        Assert.Equal(SnmpFailure.WrongAuthentication, password.Failure);
        Assert.Null(password.Credential);

        // Some agents let such a user read without encryption (the one macOS ships does). That is then said.
        Assert.True(privacy.Credential is null || privacy.Unencrypted);
        Assert.Equal(SnmpAuthProtocol.Sha1, privacy.Matched);
    }
}

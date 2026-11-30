using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Tests;

public class SnmpWalkTests
{
    private const string Table = "1.3.6.1.2.1.31.1.1.1.1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SnmpRequestOptions To(FakeSnmpAgent agent) => new()
    {
        Target = Ipv4Address.Parse("127.0.0.1"),
        Port = agent.Port,
        Timeout = TimeSpan.FromSeconds(2),
    };

    private static FakeSnmpAgent WithTable(int rows = 130)
    {
        var agent = new FakeSnmpAgent();
        for (var i = 1; i <= rows; i++)
        {
            agent.Values[$"{Table}.{i}"] = (BerTag.OctetString, Encoding.UTF8.GetBytes($"Gi1/0/{i}"));
        }

        // The next column, which a walk must not take with it.
        agent.Values["1.3.6.1.2.1.31.1.1.1.15.1"] = (BerTag.Gauge32, [100]);
        return agent;
    }

    private static SnmpCredential Credential(FakeSnmpAgent agent, SnmpVersion version) => version switch
    {
        SnmpVersion.V3 => agent.UserCredential(),
        _ => new SnmpCredential { Version = version, Community = FakeSnmpAgent.Community },
    };

    [Theory]
    [InlineData(SnmpVersion.V1)]
    [InlineData(SnmpVersion.V2c)]
    [InlineData(SnmpVersion.V3)]
    public async Task A_table_column_is_walked_in_every_version(SnmpVersion version)
    {
        await using var agent = WithTable();
        var progress = new List<int>();

        var result = await new SnmpClient().WalkAsync(To(agent), Credential(agent, version), Table, null, new Progress<int>(progress.Add), Ct);

        Assert.True(result.IsComplete, result.Detail);
        Assert.Equal(130, result.Bindings.Count);
        Assert.Equal(("Gi1/0/1", "Gi1/0/130"), (result.Bindings[0].Text, result.Bindings[^1].Text));
        Assert.Equal(version == SnmpVersion.V1 ? BerTag.GetNextRequest : BerTag.GetBulkRequest, agent.PduTypes.First());

        // One conversation: a single engine discovery for the whole walk.
        if (version == SnmpVersion.V3)
        {
            Assert.True(agent.Requests.Count < 12, $"{agent.Requests.Count} datagrams");
        }
    }

    [Fact]
    public async Task The_end_of_the_tree_ends_a_walk_in_version_1_and_2c()
    {
        await using var agent = new FakeSnmpAgent();
        foreach (var version in new[] { SnmpVersion.V1, SnmpVersion.V2c })
        {
            var result = await new SnmpClient().WalkAsync(To(agent), Credential(agent, version), "1.3.6.1.2.1.2", null, null, Ct);
            Assert.True(result.IsComplete, result.Detail);
            Assert.Equal([SnmpSystemReader.InterfaceCount], result.Bindings.Select(b => b.Oid));
        }
    }

    [Fact]
    public async Task Limits_refusals_and_faulty_agents_are_handled()
    {
        await using var agent = WithTable();
        var client = new SnmpClient();
        var credential = FakeSnmpAgent.CommunityCredential;

        var limited = await client.WalkAsync(To(agent), credential, Table, new SnmpWalkOptions { MaxRows = 25 }, null, Ct);
        Assert.Equal((25, true), (limited.Bindings.Count, limited.Truncated));

        agent.Behaviour = SnmpAgentBehaviour.BigBulkRefused;
        var smaller = await client.WalkAsync(To(agent), credential, Table, null, null, Ct);
        Assert.Equal(130, smaller.Bindings.Count);

        agent.Behaviour = SnmpAgentBehaviour.NotIncreasing;
        var stuck = await client.WalkAsync(To(agent), credential, Table, null, null, Ct);
        Assert.True(stuck.Truncated);
        Assert.Empty(stuck.Bindings);

        agent.Behaviour = SnmpAgentBehaviour.Silent;
        var silent = await client.WalkAsync(To(agent) with { Timeout = TimeSpan.FromMilliseconds(150), Retries = 0 }, credential, Table, null, null, Ct);
        Assert.Equal(SnmpFailure.NoAnswer, silent.Failure);

        agent.Behaviour = SnmpAgentBehaviour.Garbage;
        var broken = await client.WalkAsync(To(agent) with { Timeout = TimeSpan.FromMilliseconds(150), Retries = 0 }, credential, Table, null, null, Ct);
        Assert.Equal(SnmpFailure.InvalidResponse, broken.Failure);

        using var cancel = new CancellationTokenSource(100);
        agent.Behaviour = SnmpAgentBehaviour.Silent;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.WalkAsync(To(agent), credential, Table, null, null, cancel.Token));
    }

    [Fact]
    public async Task Get_next_and_bulk_are_available_one_request_at_a_time()
    {
        await using var agent = WithTable(3);
        var client = new SnmpClient();
        var next = await client.GetNextAsync(To(agent), FakeSnmpAgent.CommunityCredential, [Table], Ct);
        Assert.Equal($"{Table}.1", Assert.Single(next.Bindings).Oid);
        var bulk = await client.GetBulkAsync(To(agent), FakeSnmpAgent.CommunityCredential, [Table], 2, Ct);
        Assert.Equal(2, bulk.Bindings.Count);
        var old = await client.GetBulkAsync(To(agent), new SnmpCredential { Version = SnmpVersion.V1, Community = FakeSnmpAgent.Community }, [Table], 2, Ct);
        Assert.Equal(SnmpFailure.Refused, old.Failure);

        // Version 1 refuses a request that names a missing object; the others are asked for again.
        var partial = await client.GetAsync(To(agent), new SnmpCredential { Version = SnmpVersion.V1, Community = FakeSnmpAgent.Community }, ["1.3.6.1.2.1.1.99.0", SnmpSystemReader.Name], Ct);
        Assert.Equal("sw-lab-1", Assert.Single(partial.Bindings).Text);
    }

    [Fact]
    public async Task Contexts_reach_other_tables()
    {
        await using var agent = new FakeSnmpAgent();
        agent.Contexts["vlan-10"] = new() { [$"{Table}.1"] = (BerTag.OctetString, "ten"u8.ToArray()) };
        agent.Contexts["10"] = agent.Contexts["vlan-10"];
        var client = new SnmpClient();

        var user = await client.WalkAsync(To(agent), agent.UserCredential().With(contextName: "vlan-10"), Table, null, null, Ct);
        var community = await client.WalkAsync(To(agent), FakeSnmpAgent.CommunityCredential.With(community: $"{FakeSnmpAgent.Community}@10"), Table, null, null, Ct);

        Assert.Equal("ten", Assert.Single(user.Bindings).Text);
        Assert.Equal("ten", Assert.Single(community.Bindings).Text);
    }

    [Fact]
    public void Object_identifiers_are_ordered_by_number()
    {
        Assert.True(Oid.Compare("1.3.6.1.2", "1.3.6.1.10") < 0);
        Assert.True(Oid.Compare("1.3.6.1", "1.3.6.1.0") < 0);
        Assert.True(Oid.IsUnder("1.3.6.1.2", "1.3.6.1"));
        Assert.False(Oid.IsUnder("1.3.6.12", "1.3.6.1"));
        Assert.Equal([4u, 7u], Oid.Suffix("1.3.6.1.4.7", "1.3.6.1"));
        Assert.Null(Oid.Parse("1.3.abc"));
        Assert.Null(Oid.Parse("5.1"));
    }

    [Theory]
    [InlineData(SnmpPrivProtocol.Aes192)]
    [InlineData(SnmpPrivProtocol.Aes256)]
    [InlineData(SnmpPrivProtocol.Aes192Cisco)]
    [InlineData(SnmpPrivProtocol.Aes256Cisco)]
    public async Task Longer_AES_keys_work_in_both_forms(SnmpPrivProtocol priv)
    {
        await using var agent = new FakeSnmpAgent { Auth = SnmpAuthProtocol.Sha1, Priv = priv };
        var result = await new SnmpClient().ReadSystemAsync(To(agent), agent.UserCredential(), Ct);
        Assert.Equal(SnmpFailure.None, result.Failure);

        var short_ = SnmpSecurity.PrivacyKey(SnmpAuthProtocol.Sha1, priv, FakeSnmpAgent.PrivPassword, [0x80, 1, 2, 3, 4]);
        Assert.True(short_.Length >= SnmpSecurity.KeyLength(priv));
    }
}

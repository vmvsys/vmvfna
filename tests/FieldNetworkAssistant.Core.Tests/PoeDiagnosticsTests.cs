using FieldNetworkAssistant.Core.Infrastructure;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.Core.Tests;

public class PoeDiagnosticsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SwitchSnapshot Switch(params PoePortReading[] ports) => new()
    {
        Address = "10.0.0.2",
        CollectedAt = DateTimeOffset.UnixEpoch,
        PoePorts = ports,
    };

    [Fact]
    public async Task Ports_and_budget_of_a_switch_are_explained_with_their_sources()
    {
        await using var agent = LabNetwork.AccessSwitch();
        var snapshot = (await new SwitchCollector(new SnmpClient()).CollectAsync(LabNetwork.To(agent), FakeSnmpAgent.CommunityCredential, null, null, Ct)).Snapshot!;

        var report = PoeDiagnostics.Analyze(snapshot);

        Assert.True(report.IsAvailable);
        var camera = report.Ports[0];
        Assert.Equal((PoePortState.Delivering, 3, 15.4, "Gi1/0/1"), (camera.State, camera.Class!.Value, camera.ClassLimitWatts!.Value, camera.PortName));
        Assert.True(camera.InterfaceInferred);
        Assert.Equal((15.4, 11.2, "CISCO-POWER-ETHERNET-EXT-MIB"), (camera.Allocated.Watts!.Value, camera.Consumption.Watts!.Value, camera.Consumption.Source));

        // Without the vendor extension there is no per-port power, and none is made up from the class.
        var other = report.Ports[1];
        Assert.Null(other.Consumption.Watts);
        Assert.Equal("Not available", other.Consumption.ToString());
        Assert.Equal(PoePortState.Searching, report.Ports[2].State);
        Assert.Null(report.Ports[2].Class);

        var supply = Assert.Single(report.Supplies);
        Assert.Equal((370.0, 18.0, 352.0, 4.9), (supply.Budget.Watts!.Value, supply.Consumption.Watts!.Value, supply.Remaining.Watts!.Value, supply.UsedPercent!.Value));
        Assert.Null(supply.Allocated.Watts);
        Assert.Equal(PoeSeverity.Normal, supply.Severity);
    }

    [Fact]
    public void Faults_counters_and_an_exhausted_budget_are_reported()
    {
        var snapshot = Switch(
            new PoePortReading { Group = 1, Port = 1, AdminEnabled = true, Detection = 4 },
            new PoePortReading { Group = 1, Port = 2, AdminEnabled = true, Detection = 2, PowerDeniedCount = 3, ShortCount = 1 },
            new PoePortReading { Group = 1, Port = 3, AdminEnabled = false, Detection = 1 },
            new PoePortReading { Group = 1, Port = 4, AdminEnabled = true, Detection = 3, Classification = 5, AllocatedMilliwatts = 30_000, ConsumptionMilliwatts = 29_500, MaximumMilliwatts = 30_000 })
            with { PoeSupplies = [new PoeSupply { Group = 1, BudgetWatts = 32, ConsumptionWatts = 30, ThresholdPercent = 80, Status = 1 }] };

        var report = PoeDiagnostics.Analyze(snapshot);

        Assert.Equal([PoeSeverity.Fault, PoeSeverity.Warning, PoeSeverity.Normal, PoeSeverity.Warning], report.Ports.Select(p => p.Severity));
        Assert.Contains(report.Ports[1].Findings, f => f.Contains("refused 3 times", StringComparison.Ordinal));
        Assert.Equal(PoePortState.Disabled, report.Ports[2].State);
        Assert.Equal(4, report.Ports[3].Class);
        Assert.Equal(2, report.Supplies[0].Findings.Count);
        Assert.Equal("1.1", report.Ports[0].PortName);
        Assert.Null(report.Ports[0].IfIndex);
    }

    [Fact]
    public void Ports_of_a_stack_are_matched_by_group_and_ambiguous_names_are_not_guessed()
    {
        var stack = Switch(new PoePortReading { Group = 2, Port = 5, Detection = 3 }) with
        {
            Interfaces = [new SwitchInterface { Index = 5, Name = "Gi1/0/5" }, new SwitchInterface { Index = 105, Name = "Gi2/0/5" }],
        };
        Assert.Equal(105, PoeDiagnostics.Analyze(stack).Ports[0].IfIndex);

        var ambiguous = Switch(new PoePortReading { Group = 1, Port = 1, Detection = 3 }) with
        {
            Interfaces = [new SwitchInterface { Index = 1, Name = "Gi0/1" }, new SwitchInterface { Index = 2, Name = "Te0/1" }],
        };
        Assert.Null(PoeDiagnostics.Analyze(ambiguous).Ports[0].IfIndex);
    }

    [Fact]
    public void Missing_data_is_explained()
    {
        var empty = PoeDiagnostics.Analyze(Switch() with { Sections = [new SectionResult(CollectionSection.Poe, SectionState.Empty)] });
        Assert.False(empty.IsAvailable);
        Assert.Contains("POWER-ETHERNET-MIB", empty.Unavailable);

        Assert.Contains("not read", PoeDiagnostics.Analyze(Switch()).Unavailable);
    }
}

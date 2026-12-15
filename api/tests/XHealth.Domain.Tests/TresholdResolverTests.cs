using XHealth.Domain.Alerting;
using XHealth.Domain.Hosts;
using Xunit;

namespace XHealth.Domain.Tests;

public sealed class TresholdResolverTests
{
    private static readonly HostStatic HostStatic = new(
        Guid.NewGuid(), "host", "linux", "kernel", "cpu", 4, 8192, "x64", "1.0",
        AgentCpuAlert: 70, AgentRamAlert: 75, AgentDiskAlert: 80,
        new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Resolve_UsesThresholdPriorityChain()
    {
        var global = Rule(hostId: null, threshold: 92);
        var host = Rule(hostId: HostStatic.HostId, threshold: 88);

        var cases = new[]
        {
            (HostRule: host, GlobalRule: global, Expected: 88d),
            (HostRule: (AlertRule?)null, GlobalRule: global, Expected: 92d),
            (HostRule: (AlertRule?)null, GlobalRule: Rule(hostId: null, threshold: null), Expected: 70d),
            (HostRule: (AlertRule?)null, GlobalRule: null, Expected: 70d)
        };

        foreach (var testCase in cases)
        {
            var actual = TresholdResolver.Resolve(
                MetricKind.Cpu, testCase.HostRule, testCase.GlobalRule, HostStatic);

            Assert.Equal(testCase.Expected, actual.Treshold);
        }
    }

    [Theory]
    [InlineData(MetricKind.Cpu, 85, 3, 5)]
    [InlineData(MetricKind.Ram, 90, 3, 5)]
    [InlineData(MetricKind.Disk, 90, 1, 2)]
    [InlineData(MetricKind.HostDown, 120, 1, 0)]
    public void Resolve_UsesBuiltInThresholdAndDefaults(
        MetricKind metric,
        double threshold,
        int consecutiveSamples,
        int hysteresis)
    {
        var actual = TresholdResolver.Resolve(metric, null, null, HostStatic with
        {
            AgentCpuAlert = null,
            AgentRamAlert = null,
            AgentDiskAlert = null
        });

        Assert.Equal(threshold, actual.Treshold);
        Assert.Equal(consecutiveSamples, actual.ConsecutiveSamples);
        Assert.Equal(hysteresis, actual.Hysteresis);
        Assert.Equal(1800, actual.CooldownSeconds);
        Assert.True(actual.Enabled);
    }

    [Fact]
    public void Resolve_UsesHostRuleSettingsAlongsideInheritedThreshold()
    {
        var hostRule = Rule(hostId: HostStatic.HostId, threshold: null) with
        {
            ConsecutiveSamples = 4,
            Hysteresis = 7,
            CooldownSeconds = 12,
            Enabled = false
        };

        var actual = TresholdResolver.Resolve(MetricKind.Cpu, hostRule, null, HostStatic);

        Assert.Equal(70, actual.Treshold);
        Assert.Equal(4, actual.ConsecutiveSamples);
        Assert.Equal(7, actual.Hysteresis);
        Assert.Equal(12, actual.CooldownSeconds);
        Assert.False(actual.Enabled);
    }

    private static AlertRule Rule(Guid? hostId, int? threshold) =>
        new(1, hostId, MetricKind.Cpu, threshold, 2, 3, 10, true);
}

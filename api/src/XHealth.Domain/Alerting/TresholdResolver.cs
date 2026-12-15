using XHealth.Domain.Hosts;

namespace XHealth.Domain.Alerting;

public static class TresholdResolver
{
    public static EffectiveRule Resolve(
        MetricKind metric,
        AlertRule? hostRule,
        AlertRule? globalRule,
        HostStatic hostStatic
    )
    {
        var baseRule = hostRule ?? globalRule;

        int consecutiveSamples = baseRule?.ConsecutiveSamples ?? (metric == MetricKind.Disk || metric == MetricKind.HostDown ? 1 : 3);
        int hysteresis = baseRule?.Hysteresis ?? (metric switch
        {
            MetricKind.Cpu or MetricKind.Ram => 5,
            MetricKind.Disk => 2,
            _ => 0
        });
        int cooldownSeconds = baseRule?.CooldownSeconds ?? 1800;
        bool enabled = baseRule?.Enabled ?? true;

        // priority: hostRule -> globalRule -> agentReported (.env) -> builtInDefault
        double treshold =
            hostRule?.Treshold
            ?? globalRule?.Treshold
            ?? GetAgentReportedTreshold(metric, hostStatic)
            ?? GetBuiltInDefault(metric);

        return new EffectiveRule(
            Metric: metric,
            Treshold: treshold,
            ConsecutiveSamples: consecutiveSamples,
            Hysteresis: hysteresis,
            CooldownSeconds: cooldownSeconds,
            Enabled: enabled
        );
    }  

    private static int? GetAgentReportedTreshold(MetricKind metric, HostStatic? hostStatic) =>
        metric switch
        {
            MetricKind.Cpu => hostStatic?.AgentCpuAlert,
            MetricKind.Ram => hostStatic?.AgentRamAlert,
            MetricKind.Disk => hostStatic?.AgentDiskAlert,
            _ => null
        };

    private static int GetBuiltInDefault(MetricKind metric) =>
    metric switch
    {
        MetricKind.Cpu => 85,
        MetricKind.Ram => 90,
        MetricKind.Disk => 90,
        MetricKind.HostDown => 120,
        _ => throw new ArgumentOutOfRangeException(nameof(metric), metric, null)
    };
}
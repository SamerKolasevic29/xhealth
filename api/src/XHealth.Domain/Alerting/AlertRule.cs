namespace XHealth.Domain.Alerting;

public sealed record AlertRule(
    long Id,
    Guid? HostId,
    MetricKind Metric,
    int? Treshold,  // null = uses values from agent (.env file)
    int ConsecutiveSamples,
    int Hysteresis,
    int CooldownSeconds,
    bool Enabled
);
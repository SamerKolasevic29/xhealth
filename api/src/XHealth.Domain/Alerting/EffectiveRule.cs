namespace XHealth.Domain.Alerting;

public sealed record EffectiveRule(
    MetricKind Metric,
    double Treshold,
    int ConsecutiveSamples,
    int Hysteresis,
    int CooldownSeconds,
    bool Enabled
);

// final source of truth for one host and one metric
// treshold cannot be null
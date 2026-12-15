namespace XHealth.Domain.Alerting;

public enum NotifyStatus
{
    None,
    Pending,
    Sent,
    Supressed,
    Failed
}



public sealed record Alert(
    long Id,
    Guid HostId,
    MetricKind Metric,
    string Subject,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ResolvedAt,
    double Treshold,
    double PeakValue,
    bool BackFilled,
    NotifyStatus OpenNotify,
    NotifyStatus ResolveNotify,
    int NotifyAttempts,
    DateTimeOffset? NotifiedOpenAt,
    DateTimeOffset? NotifiedResolveAt
);

// complete record of one alert (good for looking and filtering via offsets)


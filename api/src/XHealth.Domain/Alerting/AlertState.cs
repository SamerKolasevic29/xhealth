namespace XHealth.Domain.Alerting;

public enum AlertStatus
{
    Ok,
    Firing
}

public sealed record AlertState(
    Guid HostId,
    MetricKind Metric,
    string Subject,      // mount point on disk, "" for other metrics
    AlertStatus Status,
    int BreachCount,
    DateTimeOffset? LastTs,
    DateTimeOffset? LastNotifiedAt,
    long? AlertId
)
{
    public static AlertState Initial(Guid hostId, MetricKind metric, string subject = "") =>
        new(hostId, metric, subject, AlertStatus.Ok, BreachCount: 0, LastTs: null, LastNotifiedAt: null, AlertId: null);
}
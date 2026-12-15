namespace XHealth.Domain.Alerting;

public enum MetricKind
{
    Cpu,
    Ram,
    Disk,
    HostDown
}

// enum where we defind what type of metric we are observing
namespace XHealth.Domain.Metrics;

public sealed record ProcessSnapshot(
    Guid HostId,
    DateTimeOffset Ts,
    IReadOnlyList<ProcessInfo> TopCpu,
    IReadOnlyList<ProcessInfo> TopMem
);

// record made of lists of top processes by cpu and ram separated, literally snapshot 
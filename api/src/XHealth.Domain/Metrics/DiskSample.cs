
namespace XHealth.Domain.Metrics;

public sealed record DiskSample (
    Guid HostId,
    DateTimeOffset Ts,
    string Mount,
    string Device,
    string FsType,
    long TotalKb,
    long UsedKb,
    int Pct
);

// record of single sample of one extracted disk
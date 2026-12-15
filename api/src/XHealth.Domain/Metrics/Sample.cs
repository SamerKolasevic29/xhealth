namespace XHealth.Domain.Metrics;

public sealed record Sample(
    Guid HostId,
    DateTimeOffset Ts,
    double? CpuPct, // null on first agent tick (no previous samples for delta calc)
    double RamPct,
    int RamUsedMb,
    int RamAvailMb
);

// samples of ram and cpu percentage
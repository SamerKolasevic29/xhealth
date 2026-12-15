using XHealth.Domain.Hosts;
using XHealth.Domain.Metrics;

namespace XHealth.Application.Ingest;

public sealed record IngestSample(
    string AgentId,
    DateTimeOffset Ts,
    double? CpuPct,
    double RamPct,
    int RamUsedMb,
    int RamAvailMb,
    IReadOnlyList<IngestDisk> Disks,
    IReadOnlyList<ProcessInfo> TopCpu,
    IReadOnlyList<ProcessInfo> TopMem,
    HostStatic? Static);

public sealed record IngestDisk(
    string Mount,
    string Device,
    string FsType,
    long TotalKb,
    long UsedKb,
    int Pct);

public sealed record IngestSamplesCommand(Guid HostId, IReadOnlyList<IngestSample> Samples);

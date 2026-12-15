using XHealth.Application.Options;
using XHealth.Domain.Metrics;

namespace XHealth.Application.Ingest;

public static class IngestRules
{
    public static bool IsValidSample(
        IngestSample sample,
        DateTimeOffset now,
        IngestOptions ingestOptions,
        RetentionOptions retentionOptions)
    {
        var oldestAllowed = now.AddDays(-retentionOptions.SamplesDays);
        var newestAllowed = now.AddSeconds(ingestOptions.FutureToleranceSeconds);

        return sample.Ts >= oldestAllowed
            && sample.Ts <= newestAllowed
            && (sample.CpuPct is null || IsPercentage(sample.CpuPct.Value))
            && IsPercentage(sample.RamPct)
            && sample.RamUsedMb >= 0
            && sample.RamAvailMb >= 0
            && sample.Disks.All(disk =>
                !string.IsNullOrWhiteSpace(disk.Mount)
                && disk.Pct is >= 0 and <= 100);
    }

    public static Sample ToSample(Guid hostId, IngestSample sample) =>
        new(hostId, sample.Ts, sample.CpuPct, sample.RamPct, sample.RamUsedMb, sample.RamAvailMb);

    public static IReadOnlyList<DiskSample> ToDiskSamples(Guid hostId, IngestSample sample) =>
        sample.Disks
            .Select(disk => new DiskSample(
                hostId,
                sample.Ts,
                disk.Mount,
                disk.Device,
                disk.FsType,
                disk.TotalKb,
                disk.UsedKb,
                disk.Pct))
            .ToArray();

    public static ProcessSnapshot ToProcessSnapshot(Guid hostId, IngestSample sample) =>
        new(hostId, sample.Ts, sample.TopCpu, sample.TopMem);

    private static bool IsPercentage(double value) => value is >= 0 and <= 100;
}

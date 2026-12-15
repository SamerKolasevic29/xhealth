using XHealth.Application.Abstractions;
using XHealth.Domain.Metrics;

namespace XHealth.Application.Metrics;

public sealed record GetMetricsQuery(
    Guid HostId,
    DateTimeOffset From,
    DateTimeOffset To,
    TimeSpan? Bucket = null)
{
    public TimeSpan PickBucket()
    {
        var range = To - From;
        if (range <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(To), "The end time must be after the start time.");
        }

        return Bucket ?? PickBucket(range);
    }

    public static TimeSpan PickBucket(TimeSpan range) =>
        range <= TimeSpan.FromHours(1) ? TimeSpan.FromSeconds(30)
        : range <= TimeSpan.FromHours(6) ? TimeSpan.FromMinutes(1)
        : range <= TimeSpan.FromHours(24) ? TimeSpan.FromMinutes(5)
        : range <= TimeSpan.FromDays(7) ? TimeSpan.FromMinutes(30)
        : TimeSpan.FromHours(2);
}

public sealed class GetMetricsHandler(IMetricsReader metricsReader)
{
    public async Task<MetricsResult> HandleAsync(
        GetMetricsQuery query,
        CancellationToken cancellationToken = default)
    {
        var bucket = query.PickBucket();
        if (bucket <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "The metrics bucket must be positive.");
        }

        var series = await metricsReader.GetSeriesAsync(
            query.HostId, query.From, query.To, bucket, cancellationToken);
        var disks = await metricsReader.GetDiskSeriesAsync(
            query.HostId, query.From, query.To, bucket, cancellationToken);
        return new MetricsResult(bucket, series, disks);
    }
}

public sealed record GetProcessesQuery(Guid HostId, DateTimeOffset? At = null);

public sealed class GetProcessesHandler(IMetricsReader metricsReader)
{
    public Task<ProcessSnapshot?> HandleAsync(
        GetProcessesQuery query,
        CancellationToken cancellationToken = default) =>
        metricsReader.GetNearestProcessSnapshotAsync(query.HostId, query.At, cancellationToken);
}

using System.Text.Json;
using Dapper;
using XHealth.Application.Abstractions;
using XHealth.Domain.Metrics;
using XHealth.Infrastructure.Persistence;

namespace XHealth.Infrastructure.Persistence.Repositories;

public sealed class MetricsReader(DbSession dbSession) : IMetricsReader
{
    private const string GetSeriesSql = """
        SELECT date_bin(@bucket, ts, TIMESTAMPTZ '2000-01-01') AS bucket,
               avg(cpu_pct) AS cpu_average, max(cpu_pct) AS cpu_maximum,
               avg(ram_pct) AS ram_average, max(ram_pct) AS ram_maximum
        FROM samples
        WHERE host_id = @host_id AND ts >= @from AND ts < @to
        GROUP BY 1
        ORDER BY 1;
        """;

    private const string GetDiskSeriesSql = """
        SELECT date_bin(@bucket, ts, TIMESTAMPTZ '2000-01-01') AS bucket,
               mount, avg(pct) AS average_pct, max(pct)::int AS maximum_pct
        FROM disk_samples
        WHERE host_id = @host_id AND ts >= @from AND ts < @to
        GROUP BY 1, mount
        ORDER BY 1, mount;
        """;

    private const string GetNearestProcessSnapshotSql = """
        SELECT host_id, ts, top_cpu::text AS top_cpu, top_mem::text AS top_mem
        FROM process_snapshots
        WHERE host_id = @host_id
        ORDER BY
            CASE WHEN @at IS NULL THEN ts END DESC,
            CASE WHEN @at IS NOT NULL THEN abs(extract(epoch FROM (ts - @at))) END ASC
        LIMIT 1;
        """;

    public async Task<IReadOnlyList<MetricSeriesPoint>> GetSeriesAsync(
        Guid hostId,
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan bucket,
        CancellationToken cancellationToken)
    {
        ValidateRange(from, to, bucket);
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<MetricSeriesRow>(new CommandDefinition(
            GetSeriesSql,
            new { host_id = hostId, from, to, bucket },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => new MetricSeriesPoint(
            row.Bucket,
            row.CpuAverage,
            row.CpuMaximum,
            row.RamAverage,
            row.RamMaximum)).ToArray();
    }

    public async Task<IReadOnlyList<DiskSeriesPoint>> GetDiskSeriesAsync(
        Guid hostId,
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan bucket,
        CancellationToken cancellationToken)
    {
        ValidateRange(from, to, bucket);
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<DiskSeriesRow>(new CommandDefinition(
            GetDiskSeriesSql,
            new { host_id = hostId, from, to, bucket },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => new DiskSeriesPoint(
            row.Bucket,
            row.Mount,
            row.AveragePct,
            row.MaximumPct)).ToArray();
    }

    public async Task<ProcessSnapshot?> GetNearestProcessSnapshotAsync(
        Guid hostId,
        DateTimeOffset? at,
        CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<ProcessSnapshotRow>(new CommandDefinition(
            GetNearestProcessSnapshotSql,
            new { host_id = hostId, at },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return row?.ToDomain();
    }

    private static void ValidateRange(DateTimeOffset from, DateTimeOffset to, TimeSpan bucket)
    {
        if (to <= from)
        {
            throw new ArgumentOutOfRangeException(nameof(to), "The range end must follow the range start.");
        }

        if (bucket <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(bucket), "The bucket duration must be positive.");
        }
    }

    private sealed record MetricSeriesRow(
        DateTimeOffset Bucket,
        double? CpuAverage,
        double? CpuMaximum,
        double? RamAverage,
        double? RamMaximum);

    private sealed record DiskSeriesRow(
        DateTimeOffset Bucket,
        string Mount,
        double AveragePct,
        int MaximumPct);

    private sealed record ProcessSnapshotRow(
        Guid HostId,
        DateTimeOffset Ts,
        string TopCpu,
        string TopMem)
    {
        public ProcessSnapshot ToDomain() => new(
            HostId,
            Ts,
            JsonSerializer.Deserialize<ProcessInfo[]>(TopCpu, DatabaseMapping.JsonOptions)
                ?? Array.Empty<ProcessInfo>(),
            JsonSerializer.Deserialize<ProcessInfo[]>(TopMem, DatabaseMapping.JsonOptions)
                ?? Array.Empty<ProcessInfo>());
    }
}

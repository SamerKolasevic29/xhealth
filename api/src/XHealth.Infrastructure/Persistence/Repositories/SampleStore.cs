using System.Text.Json;
using Dapper;
using XHealth.Application.Abstractions;
using XHealth.Domain.Metrics;
using XHealth.Infrastructure.Persistence;

namespace XHealth.Infrastructure.Persistence.Repositories;

public sealed class SampleStore(DbSession dbSession) : ISampleStore
{
    private const string InsertSamplesSql = """
        INSERT INTO samples (host_id, ts, cpu_pct, ram_pct, ram_used_mb, ram_avail_mb)
        SELECT @host_id, t.ts, t.cpu, t.ram_pct, t.used, t.avail
        FROM unnest(@ts, @cpu, @ram_pct, @used, @avail) AS t(ts, cpu, ram_pct, used, avail)
        ON CONFLICT (host_id, ts) DO NOTHING
        RETURNING ts;
        """;

    private const string InsertDiskSamplesSql = """
        INSERT INTO disk_samples (host_id, ts, mount, device, fstype, total_kb, used_kb, pct)
        SELECT @host_id, t.ts, t.mount, t.device, t.fstype, t.total_kb, t.used_kb, t.pct::smallint
        FROM unnest(@ts, @mount, @device, @fstype, @total_kb, @used_kb, @pct)
             AS t(ts, mount, device, fstype, total_kb, used_kb, pct)
        ON CONFLICT (host_id, ts, mount) DO NOTHING;
        """;

    private const string InsertProcessSnapshotsSql = """
        INSERT INTO process_snapshots (host_id, ts, top_cpu, top_mem)
        SELECT @host_id, t.ts, t.top_cpu::jsonb, t.top_mem::jsonb
        FROM unnest(@ts, @top_cpu, @top_mem) AS t(ts, top_cpu, top_mem)
        ON CONFLICT (host_id, ts) DO NOTHING;
        """;

    public async Task<IReadOnlySet<DateTimeOffset>> InsertSamplesAsync(
        Guid hostId,
        IReadOnlyList<Sample> samples,
        CancellationToken cancellationToken)
    {
        if (samples.Count == 0)
        {
            return new HashSet<DateTimeOffset>();
        }

        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var timestamps = await connection.QueryAsync<DateTimeOffset>(new CommandDefinition(
            InsertSamplesSql,
            new
            {
                host_id = hostId,
                ts = samples.Select(sample => sample.Ts).ToArray(),
                cpu = samples.Select(sample => sample.CpuPct).ToArray(),
                ram_pct = samples.Select(sample => sample.RamPct).ToArray(),
                used = samples.Select(sample => sample.RamUsedMb).ToArray(),
                avail = samples.Select(sample => sample.RamAvailMb).ToArray()
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return timestamps.ToHashSet();
    }

    public async Task InsertDiskSamplesAsync(
        Guid hostId,
        IReadOnlyList<DiskSample> samples,
        CancellationToken cancellationToken)
    {
        if (samples.Count == 0)
        {
            return;
        }

        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            InsertDiskSamplesSql,
            new
            {
                host_id = hostId,
                ts = samples.Select(sample => sample.Ts).ToArray(),
                mount = samples.Select(sample => sample.Mount).ToArray(),
                device = samples.Select(sample => sample.Device).ToArray(),
                fstype = samples.Select(sample => sample.FsType).ToArray(),
                total_kb = samples.Select(sample => sample.TotalKb).ToArray(),
                used_kb = samples.Select(sample => sample.UsedKb).ToArray(),
                pct = samples.Select(sample => sample.Pct).ToArray()
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    public async Task InsertProcessSnapshotsAsync(
        Guid hostId,
        IReadOnlyList<ProcessSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        if (snapshots.Count == 0)
        {
            return;
        }

        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            InsertProcessSnapshotsSql,
            new
            {
                host_id = hostId,
                ts = snapshots.Select(snapshot => snapshot.Ts).ToArray(),
                top_cpu = snapshots.Select(snapshot => JsonSerializer.Serialize(
                    snapshot.TopCpu, DatabaseMapping.JsonOptions)).ToArray(),
                top_mem = snapshots.Select(snapshot => JsonSerializer.Serialize(
                    snapshot.TopMem, DatabaseMapping.JsonOptions)).ToArray()
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }
}

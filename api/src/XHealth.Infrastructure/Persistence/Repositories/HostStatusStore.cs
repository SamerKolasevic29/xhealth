using System.Text.Json;
using Dapper;
using XHealth.Application.Abstractions;
using XHealth.Domain.Hosts;
using XHealth.Domain.Metrics;
using XHealth.Infrastructure.Persistence;

namespace XHealth.Infrastructure.Persistence.Repositories;

public sealed class HostStatusStore(DbSession dbSession) : IHostStatusStore
{
    private const string UpsertSql = """
        INSERT INTO host_status AS s (
            host_id, last_seen_at, last_sample_ts, cpu_pct, ram_pct, disks, procs)
        VALUES (@host_id, @last_seen_at, @ts, @cpu, @ram, @disks::jsonb, @procs::jsonb)
        ON CONFLICT (host_id) DO UPDATE SET
            last_seen_at = EXCLUDED.last_seen_at,
            last_sample_ts = GREATEST(s.last_sample_ts, EXCLUDED.last_sample_ts),
            cpu_pct = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.cpu_pct ELSE s.cpu_pct END,
            ram_pct = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.ram_pct ELSE s.ram_pct END,
            disks = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.disks ELSE s.disks END,
            procs = CASE WHEN EXCLUDED.last_sample_ts > s.last_sample_ts THEN EXCLUDED.procs ELSE s.procs END;
        """;

    private const string OverviewSql = """
        SELECT h.id, h.name, st.hostname, s.last_seen_at, s.cpu_pct, s.ram_pct,
               EXISTS (
                   SELECT 1 FROM alert_state a
                   WHERE a.host_id = h.id AND a.metric = 'host_down' AND a.state = 'firing'
               ) AS offline,
               (
                   SELECT count(*)::int FROM alert_state a
                   WHERE a.host_id = h.id AND a.state = 'firing' AND a.metric <> 'host_down'
               ) AS firing_alerts
        FROM hosts h
        LEFT JOIN host_static st ON st.host_id = h.id
        LEFT JOIN host_status s ON s.host_id = h.id
        WHERE h.enabled
        ORDER BY h.name;
        """;

    private const string GetByHostIdSql = """
        SELECT host_id, last_seen_at, last_sample_ts, cpu_pct, ram_pct, disks::text AS disks, procs::text AS procs
        FROM host_status
        WHERE host_id = @host_id;
        """;

    private const string GetEnabledHostsWithStatusSql = """
        SELECT h.id, h.name, h.agent_id, h.api_key_prefix, h.api_key_hash, h.enabled, h.created_at,
               s.last_seen_at, s.last_sample_ts, s.cpu_pct, s.ram_pct,
               s.disks::text AS disks, s.procs::text AS procs
        FROM hosts h
        JOIN host_status s ON s.host_id = h.id
        WHERE h.enabled
        ORDER BY h.name;
        """;

    public async Task UpsertMonotonicAsync(HostStatus status, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var processData = status.Processes is null
            ? new DatabaseMapping.ProcessData(Array.Empty<ProcessInfo>(), Array.Empty<ProcessInfo>())
            : new DatabaseMapping.ProcessData(status.Processes.TopCpu, status.Processes.TopMem);
        await connection.ExecuteAsync(new CommandDefinition(
            UpsertSql,
            new
            {
                host_id = status.HostId,
                last_seen_at = status.LastSeenAt,
                ts = status.LastSampleTs,
                cpu = status.CpuPct,
                ram = status.RamPct,
                disks = JsonSerializer.Serialize(status.Disks, DatabaseMapping.JsonOptions),
                procs = JsonSerializer.Serialize(processData, DatabaseMapping.JsonOptions)
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<HostOverviewItem>> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<HostOverviewRow>(new CommandDefinition(
            OverviewSql,
            transaction: dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => new HostOverviewItem(
            row.Id, row.Name, row.Hostname, row.LastSeenAt, row.CpuPct, row.RamPct,
            row.Offline, row.FiringAlerts)).ToArray();
    }

    public async Task<HostStatus?> GetByHostIdAsync(Guid hostId, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<HostStatusRow>(new CommandDefinition(
            GetByHostIdSql,
            new { host_id = hostId },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return row?.ToDomain();
    }

    public async Task<IReadOnlyList<EnabledHostStatus>> GetEnabledHostsWithStatusAsync(
        CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<EnabledHostWithStatusRow>(new CommandDefinition(
            GetEnabledHostsWithStatusSql,
            transaction: dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => new EnabledHostStatus(row.ToHost(), row.ToStatus())).ToArray();
    }

    private sealed record HostOverviewRow(
        Guid Id,
        string Name,
        string? Hostname,
        DateTimeOffset? LastSeenAt,
        double? CpuPct,
        double? RamPct,
        bool Offline,
        int FiringAlerts);

    private sealed record HostStatusRow(
        Guid HostId,
        DateTimeOffset LastSeenAt,
        DateTimeOffset LastSampleTs,
        double? CpuPct,
        double? RamPct,
        string Disks,
        string Procs)
    {
        public HostStatus ToDomain() => new(
            HostId,
            LastSeenAt,
            LastSampleTs,
            CpuPct,
            RamPct,
            JsonSerializer.Deserialize<DiskSample[]>(Disks, DatabaseMapping.JsonOptions)
                ?? Array.Empty<DiskSample>(),
            DatabaseMapping.DeserializeProcesses(HostId, LastSampleTs, Procs));
    }

    private sealed record EnabledHostWithStatusRow(
        Guid Id,
        string Name,
        string? AgentId,
        string ApiKeyPrefix,
        byte[] ApiKeyHash,
        bool Enabled,
        DateTimeOffset CreatedAt,
        DateTimeOffset LastSeenAt,
        DateTimeOffset LastSampleTs,
        double? CpuPct,
        double? RamPct,
        string Disks,
        string Procs)
    {
        public Host ToHost() => new(Id, Name, AgentId, ApiKeyPrefix, ApiKeyHash, Enabled, CreatedAt);

        public HostStatus ToStatus() => new(
            Id,
            LastSeenAt,
            LastSampleTs,
            CpuPct,
            RamPct,
            JsonSerializer.Deserialize<DiskSample[]>(Disks, DatabaseMapping.JsonOptions)
                ?? Array.Empty<DiskSample>(),
            DatabaseMapping.DeserializeProcesses(Id, LastSampleTs, Procs));
    }
}

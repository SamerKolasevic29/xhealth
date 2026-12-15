using Dapper;
using XHealth.Application.Abstractions;
using XHealth.Domain.Hosts;
using XHealth.Infrastructure.Persistence;

namespace XHealth.Infrastructure.Persistence.Repositories;

public sealed class HostRepository(DbSession dbSession) : IHostRepository
{
    private const string FindByKeyPrefixSql = """
        SELECT id, name, agent_id, api_key_prefix, api_key_hash, enabled, created_at
        FROM hosts
        WHERE api_key_prefix = @prefix;
        """;

    private const string FindByIdSql = """
        SELECT id, name, agent_id, api_key_prefix, api_key_hash, enabled, created_at
        FROM hosts
        WHERE id = @host_id;
        """;

    private const string GetEnabledSql = """
        SELECT id, name, agent_id, api_key_prefix, api_key_hash, enabled, created_at
        FROM hosts
        WHERE enabled;
        """;

    private const string CreateSql = """
        INSERT INTO hosts (id, name, agent_id, api_key_prefix, api_key_hash, enabled, created_at)
        VALUES (@Id, @Name, @AgentId, @ApiKeyPrefix, @ApiKeyHash, @Enabled, @CreatedAt);
        """;

    private const string BindAgentIdSql = """
        UPDATE hosts SET agent_id = @agent_id
        WHERE id = @host_id AND agent_id IS NULL;
        """;

    private const string GetStaticSql = """
        SELECT host_id, hostname, distro, kernel, cpu_model, cores, ram_total_mb, arch,
               agent_version, agent_cpu_alert, agent_ram_alert, agent_disk_alert, updated_at
        FROM host_static
        WHERE host_id = @host_id;
        """;

    private const string UpsertStaticSql = """
        INSERT INTO host_static (
            host_id, hostname, distro, kernel, cpu_model, cores, ram_total_mb, arch,
            agent_version, agent_cpu_alert, agent_ram_alert, agent_disk_alert, updated_at)
        VALUES (
            @HostId, @Hostname, @Distro, @Kernel, @CpuModel, @Cores, @RamTotalMb, @Arch,
            @AgentVersion, @AgentCpuAlert, @AgentRamAlert, @AgentDiskAlert, @UpdatedAt)
        ON CONFLICT (host_id) DO UPDATE SET
            hostname = EXCLUDED.hostname,
            distro = EXCLUDED.distro,
            kernel = EXCLUDED.kernel,
            cpu_model = EXCLUDED.cpu_model,
            cores = EXCLUDED.cores,
            ram_total_mb = EXCLUDED.ram_total_mb,
            arch = EXCLUDED.arch,
            agent_version = EXCLUDED.agent_version,
            agent_cpu_alert = EXCLUDED.agent_cpu_alert,
            agent_ram_alert = EXCLUDED.agent_ram_alert,
            agent_disk_alert = EXCLUDED.agent_disk_alert,
            updated_at = EXCLUDED.updated_at;
        """;

    public async Task<Host?> FindByKeyPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<HostRow>(new CommandDefinition(
            FindByKeyPrefixSql,
            new { prefix },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return row?.ToDomain();
    }

    public async Task<Host?> FindByIdAsync(Guid hostId, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<HostRow>(new CommandDefinition(
            FindByIdSql,
            new { host_id = hostId },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return row?.ToDomain();
    }

    public async Task<IReadOnlyList<Host>> GetEnabledAsync(CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<HostRow>(new CommandDefinition(
            GetEnabledSql,
            transaction: dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => row.ToDomain()).ToArray();
    }

    public async Task CreateAsync(Host host, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            CreateSql, host, dbSession.Transaction, cancellationToken: cancellationToken));
    }

    public async Task BindAgentIdAsync(Guid hostId, string agentId, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            BindAgentIdSql,
            new { host_id = hostId, agent_id = agentId },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        if (affected != 1)
        {
            throw new InvalidOperationException($"Could not bind agent identifier for host {hostId}.");
        }
    }

    public async Task<HostStatic?> GetStaticAsync(Guid hostId, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<HostStaticRow>(new CommandDefinition(
            GetStaticSql,
            new { host_id = hostId },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return row?.ToDomain();
    }

    public async Task UpsertStaticAsync(HostStatic hostStatic, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            UpsertStaticSql,
            hostStatic,
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    private sealed record HostRow(
        Guid Id,
        string Name,
        string? AgentId,
        string ApiKeyPrefix,
        byte[] ApiKeyHash,
        bool Enabled,
        DateTimeOffset CreatedAt)
    {
        public Host ToDomain() =>
            new(Id, Name, AgentId, ApiKeyPrefix, ApiKeyHash, Enabled, CreatedAt);
    }

    private sealed record HostStaticRow(
        Guid HostId,
        string Hostname,
        string Distro,
        string Kernel,
        string CpuModel,
        int Cores,
        int RamTotalMb,
        string Arch,
        string AgentVersion,
        int? AgentCpuAlert,
        int? AgentRamAlert,
        int? AgentDiskAlert,
        DateTimeOffset UpdatedAt)
    {
        public HostStatic ToDomain() =>
            new(HostId, Hostname, Distro, Kernel, CpuModel, Cores, RamTotalMb, Arch,
                AgentVersion, AgentCpuAlert, AgentRamAlert, AgentDiskAlert, UpdatedAt);
    }
}

using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using XHealth.Application.Abstractions;
using XHealth.Domain.Alerting;
using XHealth.Domain.Hosts;
using XHealth.Domain.Metrics;
using XHealth.Infrastructure.Persistence;
using XHealth.Infrastructure.Persistence.Repositories;
using XHealth.Infrastructure.Security;
using Xunit;

namespace XHealth.Infrastructure.Tests;

public sealed class PostgreSqlIntegrationTests : IClassFixture<PostgreSqlFixture>
{
    private readonly PostgreSqlFixture _fixture;

    public PostgreSqlIntegrationTests(PostgreSqlFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task Migrations_AreIdempotent()
    {
        await _fixture.ResetAsync();
        await _fixture.Migrator.MigrateAsync();
        await _fixture.Migrator.MigrateAsync();

        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        Assert.Equal(4, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM alert_rules WHERE host_id IS NULL;"));
    }

    [Fact]
    public async Task PartitionMaintainer_CreatesAndDropsPartitionsAndCountsDefaultRows()
    {
        await _fixture.ResetAsync();
        var hostId = await InsertHostAsync();
        await using var session = new DbSession(_fixture.DataSource);
        var maintainer = new PartitionMaintainer(session);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        Assert.Equal(2, await maintainer.EnsurePartitionsAsync("samples", today, 2, default));
        Assert.Equal(0, await maintainer.EnsurePartitionsAsync("samples", today, 2, default));
        Assert.Equal(1, await maintainer.EnsurePartitionsAsync("samples", today.AddDays(-60), 1, default));
        Assert.Equal(1, await maintainer.DropOldPartitionsAsync("samples", 30, default));

        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO samples (host_id, ts, cpu_pct, ram_pct, ram_used_mb, ram_avail_mb)
            VALUES (@host_id, TIMESTAMPTZ '2050-01-01 00:00:00+00', 1, 2, 3, 4);
            """,
            new { host_id = hostId }));

        Assert.Equal(1, await maintainer.CountDefaultPartitionRowsAsync("samples", default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => maintainer.CountDefaultPartitionRowsAsync("samples; DROP TABLE hosts", default));
    }

    [Fact]
    public async Task SampleStore_BatchInsertReturnsOnlyNewTimestamps()
    {
        await _fixture.ResetAsync();
        var hostId = await InsertHostAsync();
        var ts = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        await using var partitionSession = new DbSession(_fixture.DataSource);
        var partitionMaintainer = new PartitionMaintainer(partitionSession);
        await partitionMaintainer.EnsurePartitionsAsync(
            "samples", DateOnly.FromDateTime(ts.UtcDateTime), 1, default);
        await partitionMaintainer.EnsurePartitionsAsync(
            "disk_samples", DateOnly.FromDateTime(ts.UtcDateTime), 1, default);
        await partitionMaintainer.EnsurePartitionsAsync(
            "process_snapshots", DateOnly.FromDateTime(ts.UtcDateTime), 1, default);

        await using var sampleSession = new DbSession(_fixture.DataSource);
        var sampleStore = new SampleStore(sampleSession);
        var sample = new Sample(hostId, ts, 25, 45, 1000, 2000);
        var first = await sampleStore.InsertSamplesAsync(hostId, [sample], default);
        var replay = await sampleStore.InsertSamplesAsync(hostId, [sample], default);
        await sampleStore.InsertDiskSamplesAsync(
            hostId, [new DiskSample(hostId, ts, "/", "/dev/root", "ext4", 100, 50, 50)], default);
        await sampleStore.InsertProcessSnapshotsAsync(
            hostId,
            [new ProcessSnapshot(hostId, ts, [new ProcessInfo(42, "postgres", 3.5, 2, 1024)], [])],
            default);

        Assert.Contains(ts, first);
        Assert.Empty(replay);
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM disk_samples WHERE host_id = @host_id;", new { host_id = hostId }));
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM process_snapshots WHERE host_id = @host_id;", new { host_id = hostId }));
    }

    [Fact]
    public async Task HostStatusStore_OlderSampleDoesNotRewindLatestValues()
    {
        await _fixture.ResetAsync();
        var hostId = await InsertHostAsync();
        await using var session = new DbSession(_fixture.DataSource);
        var store = new HostStatusStore(session);
        var latestTs = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        await store.UpsertMonotonicAsync(
            Status(hostId, latestTs.AddMinutes(2), latestTs, 70, 40),
            default);
        await store.UpsertMonotonicAsync(
            Status(hostId, latestTs.AddMinutes(3), latestTs.AddMinutes(-1), 1, 2),
            default);

        var stored = await store.GetByHostIdAsync(hostId, default);

        Assert.NotNull(stored);
        Assert.Equal(latestTs, stored.LastSampleTs);
        Assert.Equal(70, stored.CpuPct);
        Assert.Equal(40, stored.RamPct);
        Assert.Equal(latestTs.AddMinutes(3), stored.LastSeenAt);
    }

    [Fact]
    public async Task MetricsReader_UsesDateBinAndReturnsNearestProcessSnapshot()
    {
        await _fixture.ResetAsync();
        var hostId = await InsertHostAsync();
        var from = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
        var to = from.AddMinutes(10);
        await using var session = new DbSession(_fixture.DataSource);
        var maintainer = new PartitionMaintainer(session);
        foreach (var table in new[] { "samples", "disk_samples", "process_snapshots" })
        {
            await maintainer.EnsurePartitionsAsync(
                table, DateOnly.FromDateTime(from.UtcDateTime), 1, default);
        }

        var samples = new SampleStore(session);
        var firstTs = from.AddMinutes(1);
        var secondTs = from.AddMinutes(2);
        await samples.InsertSamplesAsync(hostId,
            [new Sample(hostId, firstTs, 20, 40, 100, 900),
             new Sample(hostId, secondTs, 40, 60, 200, 800)], default);
        await samples.InsertDiskSamplesAsync(hostId,
            [new DiskSample(hostId, firstTs, "/", "/dev/root", "ext4", 100, 20, 20),
             new DiskSample(hostId, secondTs, "/", "/dev/root", "ext4", 100, 40, 40)], default);
        await samples.InsertProcessSnapshotsAsync(hostId,
            [new ProcessSnapshot(hostId, firstTs,
                [new ProcessInfo(42, "postgres", 3.5, 2, 1024)], [])], default);

        var reader = new MetricsReader(session);
        var series = await reader.GetSeriesAsync(hostId, from, to, TimeSpan.FromMinutes(5), default);
        var disks = await reader.GetDiskSeriesAsync(hostId, from, to, TimeSpan.FromMinutes(5), default);
        var nearest = await reader.GetNearestProcessSnapshotAsync(hostId, firstTs.AddSeconds(5), default);

        Assert.Single(series);
        Assert.Equal(30, series[0].CpuAverage);
        Assert.Equal(40, series[0].CpuMaximum);
        Assert.Equal(50, series[0].RamAverage);
        Assert.Single(disks);
        Assert.Equal(30, disks[0].AveragePct);
        Assert.Equal(40, disks[0].MaximumPct);
        Assert.NotNull(nearest);
        Assert.Equal(firstTs, nearest.Ts);
        Assert.Equal("postgres", Assert.Single(nearest.TopCpu).Name);
    }

    [Fact]
    public async Task NotificationOutbox_ClaimSkipsRowsLockedByAnotherWorker()
    {
        await _fixture.ResetAsync();
        var hostId = await InsertHostAsync();
        await using (var connection = await _fixture.DataSource.OpenConnectionAsync())
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO alerts (
                    host_id, metric, opened_at, threshold, peak_value, open_notify, resolve_notify)
                VALUES (@host_id, 'cpu', now(), 85, 90, 'pending', 'none');
                """,
                new { host_id = hostId }));
        }

        var provider = new EphemeralDataProtectionProvider();
        var protector = new SecretProtector(provider);
        await using var firstSession = new DbSession(_fixture.DataSource);
        await using var secondSession = new DbSession(_fixture.DataSource);
        await firstSession.BeginTransactionAsync(default);
        await secondSession.BeginTransactionAsync(default);
        var firstOutbox = new NotificationOutbox(firstSession, protector);
        var secondOutbox = new NotificationOutbox(secondSession, protector);

        var firstClaim = await firstOutbox.ClaimPendingAsync(20, default);
        var skippedClaim = await secondOutbox.ClaimPendingAsync(20, default);

        Assert.Single(firstClaim);
        Assert.Empty(skippedClaim);
        await secondSession.RollbackAsync(default);
        await firstSession.CommitAsync(default);
    }

    [Fact]
    public async Task NotificationChannelStore_ProtectsConfigurationAtRest()
    {
        await _fixture.ResetAsync();
        var provider = new EphemeralDataProtectionProvider();
        var protector = new SecretProtector(provider);
        await using var session = new DbSession(_fixture.DataSource);
        var store = new NotificationChannelStore(session, protector);

        var created = await store.CreateAsync(
            new NotificationChannelWrite(
                "webhook", "ops", """{"url":"https://example.test","signing_secret":"secret"}""", true),
            default);
        await using var storedValue = await _fixture.DataSource.OpenConnectionAsync();
        var protectedConfig = await storedValue.ExecuteScalarAsync<string>(
            "SELECT config->>'protected' FROM notification_channels WHERE id = @id;",
            new { id = created.Id });

        Assert.DoesNotContain("signing_secret", protectedConfig, StringComparison.Ordinal);
        Assert.Contains("signing_secret", created.Config, StringComparison.Ordinal);
        Assert.Equal(created, await store.GetByIdAsync(created.Id, default));
    }

    private async Task<Guid> InsertHostAsync()
    {
        var hostId = Guid.NewGuid();
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO hosts (id, name, api_key_prefix, api_key_hash)
            VALUES (@id, 'integration-host', @prefix, @hash);
            """,
            new { id = hostId, prefix = Guid.NewGuid().ToString("N")[..8], hash = new byte[32] }));
        return hostId;
    }

    private static HostStatus Status(
        Guid hostId,
        DateTimeOffset lastSeenAt,
        DateTimeOffset sampleTs,
        double cpu,
        double ram) =>
        new(hostId, lastSeenAt, sampleTs, cpu, ram, Array.Empty<DiskSample>(),
            new ProcessSnapshot(hostId, sampleTs, [], []));
}

public sealed class InfrastructureSecurityTests
{
    [Fact]
    public void ApiKeyHasher_GeneratesVerifiableKeyMaterial()
    {
        var hasher = new ApiKeyHasher();

        var generated = hasher.Generate();
        var prefixMarker = $"xh_{generated.Prefix}_";
        var secret = generated.PlainText[prefixMarker.Length..];

        Assert.Equal(8, generated.Prefix.Length);
        Assert.StartsWith(prefixMarker, generated.PlainText, StringComparison.Ordinal);
        Assert.Equal(43, secret.Length);
        Assert.Equal(32, generated.Hash.Length);
        Assert.True(hasher.Verify(secret, generated.Hash));
        Assert.False(hasher.Verify(secret + "x", generated.Hash));
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(secret)), generated.Hash);
    }

    [Fact]
    public void SecretProtector_RoundTripsAndDoesNotPersistPlainText()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        const string secret = """{"header_value":"private"}""";

        var encrypted = protector.Protect(secret);

        Assert.NotEqual(secret, encrypted);
        Assert.Equal(secret, protector.Unprotect(encrypted));
    }
}

public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container =
        new PostgreSqlBuilder("postgres:16").Build();

    public NpgsqlDataSource DataSource { get; private set; } = null!;
    public Migrator Migrator { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        DataSource = NpgsqlDataSource.Create(_container.GetConnectionString());
        Migrator = new Migrator(
            DataSource,
            _container.GetConnectionString(),
            NullLogger<Migrator>.Instance);
        await Migrator.MigrateAsync();
    }

    public async Task ResetAsync()
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await connection.ExecuteAsync("""
            TRUNCATE TABLE
                notification_channels, alert_state, alerts, process_snapshots, disk_samples,
                samples, host_status, host_static, alert_rules, hosts
            RESTART IDENTITY CASCADE;
            """);
        await connection.ExecuteAsync("""
            INSERT INTO alert_rules (host_id, metric, threshold, consecutive_samples, hysteresis) VALUES
                (NULL, 'cpu', NULL, 3, 5),
                (NULL, 'ram', NULL, 3, 5),
                (NULL, 'disk', NULL, 1, 2),
                (NULL, 'host_down', 120, 1, 0);
            """);
    }

    public async Task DisposeAsync()
    {
        if (DataSource is not null)
        {
            await DataSource.DisposeAsync();
        }

        await _container.DisposeAsync();
    }
}

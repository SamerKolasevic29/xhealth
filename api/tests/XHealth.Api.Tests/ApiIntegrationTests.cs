using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using XHealth.Infrastructure.Persistence;
using Xunit;

namespace XHealth.Api.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ApiIntegrationCollection : ICollectionFixture<ApiPostgreSqlFixture>
{
    public const string Name = "API PostgreSQL integration";
}

[Collection(ApiIntegrationCollection.Name)]
public sealed class ApiIntegrationTests(ApiPostgreSqlFixture fixture)
{
    [Fact]
    public async Task DashboardProvisioning_IngestAndMetricsFollowHttpContracts()
    {
        await using var factory = new ApiFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();
        await fixture.ResetAsync();

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var unauthorized = await client.GetAsync("/api/v1/hosts");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var dashboard = factory.CreateClient();
        var login = await dashboard.PostAsJsonAsync(
            "/api/v1/auth/login",
            new { username = "admin", password = "test-dashboard-password" });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);

        var provision = await dashboard.PostAsJsonAsync("/api/v1/hosts", new { name = "api-test-host" });
        Assert.Equal(HttpStatusCode.Created, provision.StatusCode);
        using var provisionJson = JsonDocument.Parse(await provision.Content.ReadAsStringAsync());
        var hostId = provisionJson.RootElement.GetProperty("host").GetProperty("id").GetGuid();
        var apiKey = provisionJson.RootElement.GetProperty("apiKey").GetString();
        Assert.False(string.IsNullOrWhiteSpace(apiKey));

        var overview = await dashboard.GetAsync("/api/v1/hosts");
        Assert.Equal(HttpStatusCode.OK, overview.StatusCode);
        Assert.Single(await overview.Content.ReadFromJsonAsync<JsonElement[]>());

        using var agent = factory.CreateClient();
        agent.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sample = SamplePayload(timestamp);

        var firstIngest = await agent.PostAsJsonAsync("/api/v1/ingest", sample);
        Assert.Equal(HttpStatusCode.OK, firstIngest.StatusCode);
        Assert.Equal(1, (await firstIngest.Content.ReadFromJsonAsync<IngestResult>())?.Accepted);

        using var invalidAgent = factory.CreateClient();
        invalidAgent.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        var mismatch = await invalidAgent.PostAsJsonAsync(
            "/api/v1/ingest",
            SamplePayload(timestamp + 1, agentId: "different-agent"));
        Assert.Equal(HttpStatusCode.Forbidden, mismatch.StatusCode);

        var replay = await agent.PostAsJsonAsync("/api/v1/ingest", sample);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(1, (await replay.Content.ReadFromJsonAsync<IngestResult>())?.Duplicates);

        var poisoned = await agent.PostAsJsonAsync(
            "/api/v1/ingest",
            new[] { SamplePayload(timestamp + 1, cpuPct: 101) });
        Assert.Equal(HttpStatusCode.OK, poisoned.StatusCode);
        Assert.Equal(1, (await poisoned.Content.ReadFromJsonAsync<IngestResult>())?.Rejected);

        var limited = await agent.PostAsJsonAsync("/api/v1/ingest", sample);
        Assert.Equal((HttpStatusCode)429, limited.StatusCode);

        var from = DateTimeOffset.FromUnixTimeSeconds(timestamp).AddMinutes(-1);
        var to = DateTimeOffset.FromUnixTimeSeconds(timestamp).AddMinutes(1);
        var metrics = await dashboard.GetAsync(
            $"/api/v1/hosts/{hostId}/metrics?from={Uri.EscapeDataString(from.ToString("O"))}" +
            $"&to={Uri.EscapeDataString(to.ToString("O"))}&bucket=30s");
        Assert.Equal(HttpStatusCode.OK, metrics.StatusCode);
        using var metricsJson = JsonDocument.Parse(await metrics.Content.ReadAsStringAsync());
        Assert.NotEmpty(metricsJson.RootElement.GetProperty("series").EnumerateArray());

        var detail = await dashboard.GetAsync($"/api/v1/hosts/{hostId}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
    }

    [Fact]
    public async Task IngestRejectsMissingCredentialsAndAcceptsArrayPayloads()
    {
        await using var factory = new ApiFactory(fixture.ConnectionString);
        using var dashboard = factory.CreateClient();
        using var client = factory.CreateClient();
        await fixture.ResetAsync();

        var unauthorized = await client.PostAsJsonAsync("/api/v1/ingest", SamplePayload(1));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        await LoginAsync(dashboard);
        var provision = await dashboard.PostAsJsonAsync("/api/v1/hosts", new { name = "array-test-host" });
        Assert.Equal(HttpStatusCode.Created, provision.StatusCode);
        using var provisionJson = JsonDocument.Parse(await provision.Content.ReadAsStringAsync());
        var apiKey = provisionJson.RootElement.GetProperty("apiKey").GetString();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var response = await client.PostAsJsonAsync(
            "/api/v1/ingest",
            new[] { SamplePayload(timestamp), SamplePayload(timestamp + 1) });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<IngestResult>();
        Assert.Equal(2, result?.Accepted);
    }

    private static async Task LoginAsync(HttpClient client)
    {
        var login = await client.PostAsJsonAsync(
            "/api/v1/auth/login",
            new { username = "admin", password = "test-dashboard-password" });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
    }

    private static object SamplePayload(long timestamp, string agentId = "api-test-agent", double cpuPct = 12.5) => new
    {
        schema = 1,
        host_id = agentId,
        ts = timestamp,
        agent_version = "test",
        cpu = new { pct = cpuPct },
        ram = new { used_mb = 100, avail_mb = 900, pct = 10.0 },
        disks = Array.Empty<object>(),
        top_cpu = Array.Empty<object>(),
        top_mem = Array.Empty<object>()
    };

    private sealed record IngestResult(int Accepted, int Duplicates, int Rejected);
}

public sealed class ApiPostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container =
        new PostgreSqlBuilder("postgres:16").Build();

    private NpgsqlDataSource? _dataSource;
    private Migrator? _migrator;

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _dataSource = NpgsqlDataSource.Create(ConnectionString);
        _migrator = new Migrator(
            _dataSource,
            ConnectionString,
            NullLogger<Migrator>.Instance);
        await _migrator.MigrateAsync();
    }

    public async Task ResetAsync()
    {
        var dataSource = _dataSource
            ?? throw new InvalidOperationException("The PostgreSQL fixture has not been initialized.");
        await using var connection = await dataSource.OpenConnectionAsync();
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
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }

        await _container.DisposeAsync();
    }
}

public sealed class ApiFactory(string connectionString) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = connectionString,
                ["DashboardAuth:Username"] = "admin",
                ["DashboardAuth:Password"] = "test-dashboard-password",
                ["RateLimit:IngestPerMinutePerHost"] = "4"
            });
        });
    }
}

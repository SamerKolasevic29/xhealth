using Dapper;
using XHealth.Application.Abstractions;
using XHealth.Domain.Alerting;
using XHealth.Infrastructure.Persistence;

namespace XHealth.Infrastructure.Persistence.Repositories;

public sealed class AlertRuleStore(DbSession dbSession) : IAlertRuleStore
{
    private const string GetGlobalRulesSql = """
        SELECT id, host_id, metric, threshold, consecutive_samples, hysteresis, cooldown_seconds, enabled
        FROM alert_rules
        WHERE host_id IS NULL
        ORDER BY id;
        """;

    private const string GetRulesForHostSql = """
        SELECT id, host_id, metric, threshold, consecutive_samples, hysteresis, cooldown_seconds, enabled
        FROM alert_rules
        WHERE host_id = @host_id
        ORDER BY id;
        """;

    private const string GetAllRulesSql = """
        SELECT id, host_id, metric, threshold, consecutive_samples, hysteresis, cooldown_seconds, enabled
        FROM alert_rules
        ORDER BY host_id NULLS FIRST, metric;
        """;

    private const string UpsertRuleSql = """
        INSERT INTO alert_rules (
            host_id, metric, threshold, consecutive_samples, hysteresis, cooldown_seconds, enabled)
        VALUES (
            @HostId, @Metric, @Threshold, @ConsecutiveSamples, @Hysteresis, @CooldownSeconds, @Enabled)
        ON CONFLICT (host_id, metric) DO UPDATE SET
            threshold = EXCLUDED.threshold,
            consecutive_samples = EXCLUDED.consecutive_samples,
            hysteresis = EXCLUDED.hysteresis,
            cooldown_seconds = EXCLUDED.cooldown_seconds,
            enabled = EXCLUDED.enabled
        RETURNING id, host_id, metric, threshold, consecutive_samples, hysteresis, cooldown_seconds, enabled;
        """;

    public Task<IReadOnlyList<AlertRule>> GetGlobalRulesAsync(CancellationToken cancellationToken) =>
        QueryRulesAsync(GetGlobalRulesSql, null, cancellationToken);

    public Task<IReadOnlyList<AlertRule>> GetRulesForHostAsync(
        Guid hostId,
        CancellationToken cancellationToken) =>
        QueryRulesAsync(GetRulesForHostSql, new { host_id = hostId }, cancellationToken);

    public Task<IReadOnlyList<AlertRule>> GetAllRulesAsync(CancellationToken cancellationToken) =>
        QueryRulesAsync(GetAllRulesSql, null, cancellationToken);

    public async Task<AlertRule> UpsertRuleAsync(AlertRuleWrite rule, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleAsync<AlertRuleRow>(new CommandDefinition(
            UpsertRuleSql,
            new
            {
                rule.HostId,
                Metric = DatabaseMapping.MetricToDatabase(rule.Metric),
                rule.Threshold,
                rule.ConsecutiveSamples,
                rule.Hysteresis,
                rule.CooldownSeconds,
                rule.Enabled
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return row.ToDomain();
    }

    private async Task<IReadOnlyList<AlertRule>> QueryRulesAsync(
        string sql,
        object? parameters,
        CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<AlertRuleRow>(new CommandDefinition(
            sql,
            parameters,
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => row.ToDomain()).ToArray();
    }

    private sealed record AlertRuleRow(
        long Id,
        Guid? HostId,
        string Metric,
        int? Threshold,
        int ConsecutiveSamples,
        int Hysteresis,
        int CooldownSeconds,
        bool Enabled)
    {
        public AlertRule ToDomain() => new(
            Id,
            HostId,
            DatabaseMapping.MetricFromDatabase(Metric),
            Threshold,
            ConsecutiveSamples,
            Hysteresis,
            CooldownSeconds,
            Enabled);
    }
}

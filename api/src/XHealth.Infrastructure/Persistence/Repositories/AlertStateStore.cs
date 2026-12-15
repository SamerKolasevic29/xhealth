using Dapper;
using XHealth.Application.Abstractions;
using XHealth.Domain.Alerting;
using XHealth.Infrastructure.Persistence;

namespace XHealth.Infrastructure.Persistence.Repositories;

public sealed class AlertStateStore(DbSession dbSession) : IAlertStateStore
{
    private const string GetStatesForHostSql = """
        SELECT host_id, metric, subject, state, breach_count, last_ts, last_notified_at, alert_id
        FROM alert_state
        WHERE host_id = @host_id
        ORDER BY metric, subject;
        """;

    private const string GetStateSql = """
        SELECT host_id, metric, subject, state, breach_count, last_ts, last_notified_at, alert_id
        FROM alert_state
        WHERE host_id = @host_id AND metric = @metric AND subject = @subject;
        """;

    private const string UpsertStateSql = """
        INSERT INTO alert_state (
            host_id, metric, subject, state, breach_count, last_ts, last_notified_at, alert_id)
        VALUES (
            @HostId, @Metric, @Subject, @Status, @BreachCount, @LastTs, @LastNotifiedAt, @AlertId)
        ON CONFLICT (host_id, metric, subject) DO UPDATE SET
            state = EXCLUDED.state,
            breach_count = EXCLUDED.breach_count,
            last_ts = EXCLUDED.last_ts,
            last_notified_at = EXCLUDED.last_notified_at,
            alert_id = EXCLUDED.alert_id;
        """;

    private const string OpenAlertSql = """
        INSERT INTO alerts (
            host_id, metric, subject, opened_at, resolved_at, threshold, peak_value,
            backfilled, open_notify, resolve_notify, notify_attempts,
            notified_open_at, notified_resolved_at)
        VALUES (
            @HostId, @Metric, @Subject, @OpenedAt, @ResolvedAt, @Treshold, @PeakValue,
            @BackFilled, @OpenNotify, @ResolveNotify, @NotifyAttempts,
            @NotifiedOpenAt, @NotifiedResolveAt)
        RETURNING id;
        """;

    private const string UpdatePeakSql = """
        UPDATE alerts
        SET peak_value = GREATEST(peak_value, @value)
        WHERE id = @alert_id AND resolved_at IS NULL;
        """;

    private const string CloseAlertSql = """
        UPDATE alerts
        SET resolved_at = @resolved_at,
            resolve_notify = CASE
                WHEN @suppress OR open_notify IN ('suppressed', 'none') THEN 'suppressed'
                ELSE 'pending'
            END
        WHERE id = @alert_id AND resolved_at IS NULL;
        """;

    private const string GetAlertsSql = """
        SELECT id, host_id, metric, subject, opened_at, resolved_at, threshold, peak_value,
               backfilled, open_notify, resolve_notify, notify_attempts,
               notified_open_at, notified_resolved_at
        FROM alerts
        WHERE (@host_id IS NULL OR host_id = @host_id)
          AND (@state IS NULL OR ((@state = 'firing') = (resolved_at IS NULL)))
          AND (@from IS NULL OR opened_at >= @from)
          AND (@to IS NULL OR opened_at < @to)
        ORDER BY opened_at DESC, id DESC;
        """;

    private const string CloseStaleAlertsSql = """
        UPDATE alerts
        SET resolved_at = now(), resolve_notify = 'suppressed'
        WHERE resolved_at IS NULL
          AND id IN (
              SELECT alert_id
              FROM alert_state
              WHERE metric = 'disk' AND subject <> ''
                AND last_ts < now() - make_interval(days => @stale_days)
                AND alert_id IS NOT NULL
          );
        """;

    private const string DeleteStaleStatesSql = """
        DELETE FROM alert_state
        WHERE metric = 'disk' AND subject <> ''
          AND last_ts < now() - make_interval(days => @stale_days);
        """;

    public async Task<IReadOnlyList<AlertState>> GetStatesForHostAsync(
        Guid hostId,
        CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<AlertStateRow>(new CommandDefinition(
            GetStatesForHostSql,
            new { host_id = hostId },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => row.ToDomain()).ToArray();
    }

    public async Task<AlertState?> GetStateAsync(
        Guid hostId,
        MetricKind metric,
        string subject,
        CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<AlertStateRow>(new CommandDefinition(
            GetStateSql,
            new
            {
                host_id = hostId,
                metric = DatabaseMapping.MetricToDatabase(metric),
                subject
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return row?.ToDomain();
    }

    public async Task UpsertStateAsync(AlertState state, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            UpsertStateSql,
            new
            {
                state.HostId,
                Metric = DatabaseMapping.MetricToDatabase(state.Metric),
                state.Subject,
                Status = DatabaseMapping.AlertStatusToDatabase(state.Status),
                state.BreachCount,
                state.LastTs,
                state.LastNotifiedAt,
                state.AlertId
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    public async Task<Alert> OpenAlertAsync(Alert alert, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var id = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            OpenAlertSql,
            new
            {
                alert.HostId,
                Metric = DatabaseMapping.MetricToDatabase(alert.Metric),
                alert.Subject,
                alert.OpenedAt,
                alert.ResolvedAt,
                alert.Treshold,
                alert.PeakValue,
                alert.BackFilled,
                OpenNotify = DatabaseMapping.NotifyStatusToDatabase(alert.OpenNotify),
                ResolveNotify = DatabaseMapping.NotifyStatusToDatabase(alert.ResolveNotify),
                alert.NotifyAttempts,
                alert.NotifiedOpenAt,
                alert.NotifiedResolveAt
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return alert with { Id = id };
    }

    public async Task UpdatePeakValueAsync(
        long alertId,
        double value,
        CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var updated = await connection.ExecuteAsync(new CommandDefinition(
            UpdatePeakSql,
            new { alert_id = alertId, value },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        if (updated != 1)
        {
            throw new InvalidOperationException($"Open alert {alertId} was not found for peak update.");
        }
    }

    public async Task CloseAlertAsync(
        long alertId,
        DateTimeOffset resolvedAt,
        bool suppressResolveNotification,
        CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            CloseAlertSql,
            new
            {
                alert_id = alertId,
                resolved_at = resolvedAt,
                suppress = suppressResolveNotification
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<Alert>> GetAlertsAsync(
        AlertQuery query,
        CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<AlertRow>(new CommandDefinition(
            GetAlertsSql,
            new
            {
                host_id = query.HostId,
                state = query.State is null ? null : DatabaseMapping.AlertStatusToDatabase(query.State.Value),
                from = query.From,
                to = query.To
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => row.ToDomain()).ToArray();
    }

    public async Task<int> CleanupStaleMountStatesAsync(
        int staleDays,
        CancellationToken cancellationToken)
    {
        if (staleDays < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(staleDays));
        }

        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            CloseStaleAlertsSql,
            new { stale_days = staleDays },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return await connection.ExecuteAsync(new CommandDefinition(
            DeleteStaleStatesSql,
            new { stale_days = staleDays },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    private sealed record AlertStateRow(
        Guid HostId,
        string Metric,
        string Subject,
        string State,
        int BreachCount,
        DateTimeOffset? LastTs,
        DateTimeOffset? LastNotifiedAt,
        long? AlertId)
    {
        public AlertState ToDomain() => new(
            HostId,
            DatabaseMapping.MetricFromDatabase(Metric),
            Subject,
            DatabaseMapping.AlertStatusFromDatabase(State),
            BreachCount,
            LastTs,
            LastNotifiedAt,
            AlertId);
    }

    private sealed record AlertRow(
        long Id,
        Guid HostId,
        string Metric,
        string Subject,
        DateTimeOffset OpenedAt,
        DateTimeOffset? ResolvedAt,
        double Treshold,
        double PeakValue,
        bool BackFilled,
        string OpenNotify,
        string ResolveNotify,
        int NotifyAttempts,
        DateTimeOffset? NotifiedOpenAt,
        DateTimeOffset? NotifiedResolvedAt)
    {
        public Alert ToDomain() => new(
            Id,
            HostId,
            DatabaseMapping.MetricFromDatabase(Metric),
            Subject,
            OpenedAt,
            ResolvedAt,
            Treshold,
            PeakValue,
            BackFilled,
            DatabaseMapping.NotifyStatusFromDatabase(OpenNotify),
            DatabaseMapping.NotifyStatusFromDatabase(ResolveNotify),
            NotifyAttempts,
            NotifiedOpenAt,
            NotifiedResolvedAt);
    }
}

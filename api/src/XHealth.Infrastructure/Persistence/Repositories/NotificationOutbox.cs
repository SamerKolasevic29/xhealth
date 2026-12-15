using Dapper;
using XHealth.Application.Abstractions;
using XHealth.Domain.Alerting;
using XHealth.Infrastructure.Persistence;
using XHealth.Infrastructure.Security;

namespace XHealth.Infrastructure.Persistence.Repositories;

public sealed class NotificationOutbox(DbSession dbSession, ISecretProtector secretProtector) :
    INotificationOutbox
{
    private const string ClaimPendingSql = """
        SELECT a.id AS alert_id, a.host_id, h.name AS host_name, a.metric, a.subject,
               a.opened_at, a.resolved_at, a.threshold, a.peak_value,
               a.open_notify, a.resolve_notify, a.notify_attempts
        FROM alerts a
        JOIN hosts h ON h.id = a.host_id
        WHERE a.open_notify = 'pending' OR a.resolve_notify = 'pending'
        ORDER BY a.id
        LIMIT @batch_size
        FOR UPDATE OF a SKIP LOCKED;
        """;

    private const string GetEnabledChannelsSql = """
        SELECT id, kind, name, config->>'protected' AS protected_config, enabled, created_at
        FROM notification_channels
        WHERE enabled
        ORDER BY id;
        """;

    private const string MarkOpenSentSql = """
        UPDATE alerts
        SET open_notify = 'sent', notified_open_at = now()
        WHERE id = @alert_id AND open_notify = 'pending';
        """;

    private const string MarkResolveSentSql = """
        UPDATE alerts
        SET resolve_notify = 'sent', notified_resolved_at = now()
        WHERE id = @alert_id AND resolve_notify = 'pending';
        """;

    private const string RecordFailureSql = """
        UPDATE alerts
        SET notify_attempts = notify_attempts + 1,
            open_notify = CASE
                WHEN @event_kind = 'opened' AND notify_attempts + 1 >= @max_attempts
                THEN 'failed' ELSE open_notify END,
            resolve_notify = CASE
                WHEN @event_kind = 'resolved' AND notify_attempts + 1 >= @max_attempts
                THEN 'failed' ELSE resolve_notify END
        WHERE id = @alert_id
          AND ((@event_kind = 'opened' AND open_notify = 'pending')
            OR (@event_kind = 'resolved' AND resolve_notify = 'pending'));
        """;

    public async Task<IReadOnlyList<PendingNotification>> ClaimPendingAsync(
        int batchSize,
        CancellationToken cancellationToken)
    {
        if (batchSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        }

        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<PendingNotificationRow>(new CommandDefinition(
            ClaimPendingSql,
            new { batch_size = batchSize },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => row.ToDomain()).ToArray();
    }

    public async Task<IReadOnlyList<NotificationChannel>> GetEnabledChannelsAsync(
        CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<NotificationChannelRow>(new CommandDefinition(
            GetEnabledChannelsSql,
            transaction: dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(row => row.ToDomain(secretProtector)).ToArray();
    }

    public async Task MarkSentAsync(
        PendingNotification notification,
        NotificationEventKind eventKind,
        CancellationToken cancellationToken)
    {
        var sql = eventKind switch
        {
            NotificationEventKind.Opened => MarkOpenSentSql,
            NotificationEventKind.Resolved => MarkResolveSentSql,
            _ => throw new ArgumentOutOfRangeException(nameof(eventKind), eventKind, null)
        };
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            sql,
            new { alert_id = notification.Payload.AlertId },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    public async Task RecordFailureAsync(
        PendingNotification notification,
        NotificationEventKind eventKind,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        if (maxAttempts < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        }

        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            RecordFailureSql,
            new
            {
                alert_id = notification.Payload.AlertId,
                event_kind = eventKind switch
                {
                    NotificationEventKind.Opened => "opened",
                    NotificationEventKind.Resolved => "resolved",
                    _ => throw new ArgumentOutOfRangeException(nameof(eventKind), eventKind, null)
                },
                max_attempts = maxAttempts
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    private sealed record PendingNotificationRow(
        long AlertId,
        Guid HostId,
        string HostName,
        string Metric,
        string Subject,
        DateTimeOffset OpenedAt,
        DateTimeOffset? ResolvedAt,
        double Threshold,
        double PeakValue,
        string OpenNotify,
        string ResolveNotify,
        int NotifyAttempts)
    {
        public PendingNotification ToDomain() => new(
            new NotificationPayload(
                AlertId,
                HostId,
                HostName,
                DatabaseMapping.MetricFromDatabase(Metric),
                Subject,
                OpenedAt,
                ResolvedAt,
                Threshold,
                PeakValue),
            DatabaseMapping.NotifyStatusFromDatabase(OpenNotify),
            DatabaseMapping.NotifyStatusFromDatabase(ResolveNotify),
            NotifyAttempts);
    }

    private sealed record NotificationChannelRow(
        long Id,
        string Kind,
        string Name,
        string ProtectedConfig,
        bool Enabled,
        DateTimeOffset CreatedAt)
    {
        public NotificationChannel ToDomain(ISecretProtector protector) =>
            new(Id, Kind, Name, protector.Unprotect(ProtectedConfig), Enabled, CreatedAt);
    }
}

using XHealth.Domain.Alerting;
using XHealth.Domain.Hosts;
using XHealth.Domain.Metrics;

namespace XHealth.Application.Abstractions;

public interface IUnitOfWork
{
    Task BeginTransactionAsync(CancellationToken cancellationToken);
    Task AcquireHostLockAsync(Guid hostId, CancellationToken cancellationToken);
    Task<bool> TryAcquireWorkerLockAsync(long key, CancellationToken cancellationToken);
    Task CommitAsync(CancellationToken cancellationToken);
    Task RollbackAsync(CancellationToken cancellationToken);
}

public interface IApiKeyHasher
{
    ApiKeyMaterial Generate();
    bool Verify(string secret, ReadOnlySpan<byte> expectedHash);
}

public interface IHostRepository
{
    Task<Host?> FindByKeyPrefixAsync(string prefix, CancellationToken cancellationToken);
    Task<Host?> FindByIdAsync(Guid hostId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Host>> GetEnabledAsync(CancellationToken cancellationToken);
    Task CreateAsync(Host host, CancellationToken cancellationToken);
    Task BindAgentIdAsync(Guid hostId, string agentId, CancellationToken cancellationToken);
    Task<HostStatic?> GetStaticAsync(Guid hostId, CancellationToken cancellationToken);
    Task UpsertStaticAsync(HostStatic hostStatic, CancellationToken cancellationToken);
}

public interface ISampleStore
{
    Task<IReadOnlySet<DateTimeOffset>> InsertSamplesAsync(
        Guid hostId,
        IReadOnlyList<Sample> samples,
        CancellationToken cancellationToken);

    Task InsertDiskSamplesAsync(
        Guid hostId,
        IReadOnlyList<DiskSample> samples,
        CancellationToken cancellationToken);

    Task InsertProcessSnapshotsAsync(
        Guid hostId,
        IReadOnlyList<ProcessSnapshot> snapshots,
        CancellationToken cancellationToken);
}

public interface IHostStatusStore
{
    Task UpsertMonotonicAsync(HostStatus status, CancellationToken cancellationToken);
    Task<IReadOnlyList<HostOverviewItem>> GetOverviewAsync(CancellationToken cancellationToken);
    Task<HostStatus?> GetByHostIdAsync(Guid hostId, CancellationToken cancellationToken);
    Task<IReadOnlyList<EnabledHostStatus>> GetEnabledHostsWithStatusAsync(CancellationToken cancellationToken);
}

public interface IAlertRuleStore
{
    Task<IReadOnlyList<AlertRule>> GetGlobalRulesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<AlertRule>> GetRulesForHostAsync(Guid hostId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AlertRule>> GetAllRulesAsync(CancellationToken cancellationToken);
    Task<AlertRule> UpsertRuleAsync(AlertRuleWrite rule, CancellationToken cancellationToken);
}

public interface IAlertStateStore
{
    Task<IReadOnlyList<AlertState>> GetStatesForHostAsync(Guid hostId, CancellationToken cancellationToken);
    Task<AlertState?> GetStateAsync(
        Guid hostId,
        MetricKind metric,
        string subject,
        CancellationToken cancellationToken);

    Task UpsertStateAsync(AlertState state, CancellationToken cancellationToken);
    Task<Alert> OpenAlertAsync(Alert alert, CancellationToken cancellationToken);
    Task UpdatePeakValueAsync(long alertId, double value, CancellationToken cancellationToken);
    Task CloseAlertAsync(
        long alertId,
        DateTimeOffset resolvedAt,
        bool suppressResolveNotification,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<Alert>> GetAlertsAsync(AlertQuery query, CancellationToken cancellationToken);
    Task<int> CleanupStaleMountStatesAsync(int staleDays, CancellationToken cancellationToken);
}

public interface IMetricsReader
{
    Task<IReadOnlyList<MetricSeriesPoint>> GetSeriesAsync(
        Guid hostId,
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan bucket,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<DiskSeriesPoint>> GetDiskSeriesAsync(
        Guid hostId,
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan bucket,
        CancellationToken cancellationToken);

    Task<ProcessSnapshot?> GetNearestProcessSnapshotAsync(
        Guid hostId,
        DateTimeOffset? at,
        CancellationToken cancellationToken);
}

public interface INotificationOutbox
{
    Task<IReadOnlyList<PendingNotification>> ClaimPendingAsync(
        int batchSize,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<NotificationChannel>> GetEnabledChannelsAsync(CancellationToken cancellationToken);
    Task MarkSentAsync(
        PendingNotification notification,
        NotificationEventKind eventKind,
        CancellationToken cancellationToken);
    Task RecordFailureAsync(
        PendingNotification notification,
        NotificationEventKind eventKind,
        int maxAttempts,
        CancellationToken cancellationToken);
}

public interface INotificationChannelStore
{
    Task<IReadOnlyList<NotificationChannel>> GetAllAsync(CancellationToken cancellationToken);
    Task<NotificationChannel?> GetByIdAsync(long id, CancellationToken cancellationToken);
    Task<NotificationChannel> CreateAsync(
        NotificationChannelWrite channel,
        CancellationToken cancellationToken);

    Task<NotificationChannel?> UpdateAsync(
        long id,
        NotificationChannelWrite channel,
        CancellationToken cancellationToken);

    Task<bool> DeleteAsync(long id, CancellationToken cancellationToken);
}

public interface INotificationChannel
{
    string Kind { get; }
    Task SendAsync(
        NotificationChannel channel,
        NotificationPayload payload,
        CancellationToken cancellationToken);
}

public interface IPartitionMaintainer
{
    Task<int> EnsurePartitionsAsync(
        string tableName,
        DateOnly fromDate,
        int days,
        CancellationToken cancellationToken);

    Task<int> DropOldPartitionsAsync(
        string tableName,
        int keepDays,
        CancellationToken cancellationToken);

    Task<long> CountDefaultPartitionRowsAsync(string tableName, CancellationToken cancellationToken);
}

public interface IRealtimePublisher
{
    Task PublishSampleAsync(Guid hostId, HostStatus status, CancellationToken cancellationToken);
    Task PublishAlertOpenedAsync(Alert alert, CancellationToken cancellationToken);
    Task PublishAlertResolvedAsync(Alert alert, CancellationToken cancellationToken);
    Task PublishHostOfflineAsync(Guid hostId, CancellationToken cancellationToken);
    Task PublishHostOnlineAsync(Guid hostId, CancellationToken cancellationToken);
}

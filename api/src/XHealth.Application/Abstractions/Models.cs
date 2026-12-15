using XHealth.Domain.Alerting;
using XHealth.Domain.Hosts;
using XHealth.Domain.Metrics;

namespace XHealth.Application.Abstractions;

public sealed record ApiKeyMaterial(string PlainText, string Prefix, byte[] Hash);

public sealed record HostStatus(
    Guid HostId,
    DateTimeOffset LastSeenAt,
    DateTimeOffset LastSampleTs,
    double? CpuPct,
    double? RamPct,
    IReadOnlyList<DiskSample> Disks,
    ProcessSnapshot? Processes);

public sealed record HostOverviewItem(
    Guid Id,
    string Name,
    string? Hostname,
    DateTimeOffset? LastSeenAt,
    double? CpuPct,
    double? RamPct,
    bool Offline,
    int FiringAlerts);

public sealed record EnabledHostStatus(Host Host, HostStatus Status);

public sealed record AlertQuery(
    Guid? HostId = null,
    AlertStatus? State = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null);

public sealed record AlertRuleWrite(
    Guid? HostId,
    MetricKind Metric,
    int? Threshold,
    int ConsecutiveSamples,
    int Hysteresis,
    int CooldownSeconds,
    bool Enabled);

public sealed record MetricSeriesPoint(
    DateTimeOffset Bucket,
    double? CpuAverage,
    double? CpuMaximum,
    double? RamAverage,
    double? RamMaximum);

public sealed record DiskSeriesPoint(
    DateTimeOffset Bucket,
    string Mount,
    double AveragePct,
    int MaximumPct);

public sealed record MetricsResult(
    TimeSpan Bucket,
    IReadOnlyList<MetricSeriesPoint> Series,
    IReadOnlyList<DiskSeriesPoint> Disks);

public sealed record NotificationChannel(
    long Id,
    string Kind,
    string Name,
    string Config,
    bool Enabled,
    DateTimeOffset CreatedAt);

public sealed record NotificationChannelWrite(string Kind, string Name, string Config, bool Enabled);

public sealed record NotificationPayload(
    long AlertId,
    Guid HostId,
    string HostName,
    MetricKind Metric,
    string Subject,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ResolvedAt,
    double Threshold,
    double PeakValue,
    NotificationEventKind EventKind = NotificationEventKind.Opened);

public enum NotificationEventKind
{
    Opened,
    Resolved
}

public sealed record PendingNotification(
    NotificationPayload Payload,
    NotifyStatus OpenNotify,
    NotifyStatus ResolveNotify,
    int NotifyAttempts);

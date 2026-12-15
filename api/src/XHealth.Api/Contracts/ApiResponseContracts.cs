using System.Text.Json;
using XHealth.Application.Abstractions;
using XHealth.Application.Hosts;
using XHealth.Domain.Alerting;
using XHealth.Domain.Hosts;

namespace XHealth.Api.Contracts;

public sealed record HostSummaryResponse(
    Guid Id,
    string Name,
    string? AgentId,
    bool Enabled,
    DateTimeOffset CreatedAt)
{
    public static HostSummaryResponse From(XHealth.Domain.Hosts.Host host) =>
        new(host.Id, host.Name, host.AgentId, host.Enabled, host.CreatedAt);
}

public sealed record HostDetailResponse(
    HostSummaryResponse Host,
    HostStatic? Static,
    HostStatus? Status,
    IReadOnlyList<EffectiveRuleResponse> EffectiveRules)
{
    public static HostDetailResponse From(HostDetail detail) =>
        new(
            HostSummaryResponse.From(detail.Host),
            detail.Static,
            detail.Status,
            detail.EffectiveRules.Select(EffectiveRuleResponse.From).ToArray());
}

public sealed record EffectiveRuleResponse(
    MetricKind Metric,
    double Threshold,
    int ConsecutiveSamples,
    int Hysteresis,
    int CooldownSeconds,
    bool Enabled)
{
    public static EffectiveRuleResponse From(EffectiveRule rule) =>
        new(rule.Metric, rule.Treshold, rule.ConsecutiveSamples, rule.Hysteresis,
            rule.CooldownSeconds, rule.Enabled);
}

public sealed record ProvisionHostResponse(HostSummaryResponse Host, string ApiKey);

public sealed record AlertResponse(
    long Id,
    Guid HostId,
    MetricKind Metric,
    string Subject,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ResolvedAt,
    double Threshold,
    double PeakValue,
    bool Backfilled,
    NotifyStatus OpenNotify,
    NotifyStatus ResolveNotify,
    int NotifyAttempts)
{
    public static AlertResponse From(Alert alert) =>
        new(alert.Id, alert.HostId, alert.Metric, alert.Subject, alert.OpenedAt,
            alert.ResolvedAt, alert.Treshold, alert.PeakValue, alert.BackFilled,
            alert.OpenNotify, alert.ResolveNotify, alert.NotifyAttempts);
}

public sealed record AlertRuleRequest(
    Guid? HostId,
    string Metric,
    int? Threshold,
    int ConsecutiveSamples,
    int Hysteresis,
    int CooldownSeconds,
    bool Enabled);

public sealed record AlertRuleResponse(
    long Id,
    Guid? HostId,
    MetricKind Metric,
    int? Threshold,
    int ConsecutiveSamples,
    int Hysteresis,
    int CooldownSeconds,
    bool Enabled)
{
    public static AlertRuleResponse From(AlertRule rule) =>
        new(rule.Id, rule.HostId, rule.Metric, rule.Treshold, rule.ConsecutiveSamples,
            rule.Hysteresis, rule.CooldownSeconds, rule.Enabled);
}

public sealed record NotificationChannelRequest(
    string Kind,
    string Name,
    JsonElement Config,
    bool Enabled = true);

public sealed record NotificationChannelResponse(
    long Id,
    string Kind,
    string Name,
    JsonElement Config,
    bool Enabled,
    DateTimeOffset CreatedAt)
{
    public static NotificationChannelResponse From(NotificationChannel channel)
    {
        using var document = JsonDocument.Parse(channel.Config);
        return new NotificationChannelResponse(
            channel.Id,
            channel.Kind,
            channel.Name,
            document.RootElement.Clone(),
            channel.Enabled,
            channel.CreatedAt);
    }
}

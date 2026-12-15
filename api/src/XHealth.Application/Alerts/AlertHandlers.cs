using XHealth.Application.Abstractions;
using XHealth.Domain.Alerting;

namespace XHealth.Application.Alerts;

public sealed class GetAlertsHandler(IAlertStateStore alertStates)
{
    public Task<IReadOnlyList<Alert>> HandleAsync(
        AlertQuery query,
        CancellationToken cancellationToken = default) =>
        alertStates.GetAlertsAsync(query, cancellationToken);
}

public sealed class GetAlertRulesHandler(IAlertRuleStore alertRules)
{
    public Task<IReadOnlyList<AlertRule>> HandleAsync(
        CancellationToken cancellationToken = default) =>
        alertRules.GetAllRulesAsync(cancellationToken);
}

public sealed class UpsertAlertRuleHandler(IAlertRuleStore alertRules)
{
    public Task<AlertRule> HandleAsync(
        AlertRuleWrite rule,
        CancellationToken cancellationToken = default)
    {
        if (rule.ConsecutiveSamples < 1
            || rule.Hysteresis < 0
            || rule.CooldownSeconds < 0
            || (rule.Metric != MetricKind.HostDown
                && rule.Threshold is not null and (< 1 or > 100))
            || (rule.Metric == MetricKind.HostDown && rule.Threshold is < 1))
        {
            throw new ArgumentOutOfRangeException(nameof(rule), "The alert rule contains invalid values.");
        }

        return alertRules.UpsertRuleAsync(rule, cancellationToken);
    }
}

public sealed class GetNotificationChannelsHandler(INotificationChannelStore channels)
{
    public Task<IReadOnlyList<NotificationChannel>> HandleAsync(
        CancellationToken cancellationToken = default) =>
        channels.GetAllAsync(cancellationToken);
}

public sealed class GetNotificationChannelHandler(INotificationChannelStore channels)
{
    public Task<NotificationChannel?> HandleAsync(
        long id,
        CancellationToken cancellationToken = default) =>
        channels.GetByIdAsync(id, cancellationToken);
}

public sealed class CreateNotificationChannelHandler(INotificationChannelStore channels)
{
    public Task<NotificationChannel> HandleAsync(
        NotificationChannelWrite channel,
        CancellationToken cancellationToken = default) =>
        channels.CreateAsync(channel, cancellationToken);
}

public sealed class UpdateNotificationChannelHandler(INotificationChannelStore channels)
{
    public Task<NotificationChannel?> HandleAsync(
        long id,
        NotificationChannelWrite channel,
        CancellationToken cancellationToken = default) =>
        channels.UpdateAsync(id, channel, cancellationToken);
}

public sealed class DeleteNotificationChannelHandler(INotificationChannelStore channels)
{
    public Task<bool> HandleAsync(long id, CancellationToken cancellationToken = default) =>
        channels.DeleteAsync(id, cancellationToken);
}

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XHealth.Application.Abstractions;
using XHealth.Application.Options;
using XHealth.Domain.Alerting;
using XHealth.Domain.Hosts;

namespace XHealth.Application.Monitoring;

public sealed class CheckHostsDownHandler(
    IUnitOfWork unitOfWork,
    IHostStatusStore hostStatuses,
    IAlertRuleStore alertRules,
    IAlertStateStore alertStates,
    IRealtimePublisher realtimePublisher,
    TimeProvider timeProvider,
    IOptions<AlertingOptions> options,
    ILogger<CheckHostsDownHandler> logger)
{
    private const long WorkerLockKey = 700001;

    public async Task HandleAsync(CancellationToken cancellationToken = default)
    {
        await unitOfWork.BeginTransactionAsync(cancellationToken);
        var offlineHosts = new List<Guid>();
        var openedAlerts = new List<Alert>();
        try
        {
            if (!await unitOfWork.TryAcquireWorkerLockAsync(WorkerLockKey, cancellationToken))
            {
                await unitOfWork.RollbackAsync(cancellationToken);
                return;
            }

            var now = timeProvider.GetUtcNow();
            var globalRules = await alertRules.GetGlobalRulesAsync(cancellationToken);
            foreach (var item in await hostStatuses.GetEnabledHostsWithStatusAsync(cancellationToken))
            {
                var existing = await alertStates.GetStateAsync(
                    item.Host.Id, MetricKind.HostDown, string.Empty, cancellationToken);
                if (existing?.Status == AlertStatus.Firing)
                {
                    continue;
                }

                var hostRules = await alertRules.GetRulesForHostAsync(item.Host.Id, cancellationToken);
                var rule = ResolveHostDownRule(hostRules, globalRules, item.Host.Id, options.Value.HostDownDefaultSeconds);
                if (!rule.Enabled || now - item.Status.LastSeenAt < TimeSpan.FromSeconds(rule.Treshold))
                {
                    continue;
                }

                var state = existing ?? AlertState.Initial(item.Host.Id, MetricKind.HostDown);
                var inCooldown = state.LastNotifiedAt is not null
                    && now - state.LastNotifiedAt.Value < TimeSpan.FromSeconds(rule.CooldownSeconds);
                var notifyStatus = inCooldown ? NotifyStatus.Supressed : NotifyStatus.Pending;
                var alert = await alertStates.OpenAlertAsync(
                    new Alert(
                        0,
                        item.Host.Id,
                        MetricKind.HostDown,
                        string.Empty,
                        now,
                        null,
                        rule.Treshold,
                        (now - item.Status.LastSeenAt).TotalSeconds,
                        false,
                        notifyStatus,
                        NotifyStatus.None,
                        0,
                        null,
                        null),
                    cancellationToken);
                var firingState = state with
                {
                    Status = AlertStatus.Firing,
                    BreachCount = 0,
                    LastTs = item.Status.LastSampleTs,
                    LastNotifiedAt = notifyStatus == NotifyStatus.Pending ? now : state.LastNotifiedAt,
                    AlertId = alert.Id
                };
                await alertStates.UpsertStateAsync(firingState, cancellationToken);
                offlineHosts.Add(item.Host.Id);
                openedAlerts.Add(alert);
            }

            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }

        foreach (var hostId in offlineHosts)
        {
            await TryPublishAsync(
                () => realtimePublisher.PublishHostOfflineAsync(hostId, cancellationToken),
                "host offline", hostId);
        }

        foreach (var alert in openedAlerts)
        {
            await TryPublishAsync(
                () => realtimePublisher.PublishAlertOpenedAsync(alert, cancellationToken),
                "alert opened", alert.HostId);
        }
    }

    private static EffectiveRule ResolveHostDownRule(
        IReadOnlyList<AlertRule> hostRules,
        IReadOnlyList<AlertRule> globalRules,
        Guid hostId,
        int defaultThresholdSeconds)
    {
        var staticInfo = new HostStatic(
            hostId, string.Empty, string.Empty, string.Empty, string.Empty, 0, 0, string.Empty,
            string.Empty, null, null, null, DateTimeOffset.UnixEpoch);
        var hostRule = hostRules.FirstOrDefault(rule => rule.Metric == MetricKind.HostDown);
        var globalRule = globalRules.FirstOrDefault(rule => rule.Metric == MetricKind.HostDown);
        var resolved = TresholdResolver.Resolve(
            MetricKind.HostDown,
            hostRule,
            globalRule,
            staticInfo);
        return resolved with
        {
            Treshold = hostRule?.Treshold ?? globalRule?.Treshold ?? defaultThresholdSeconds
        };
    }

    private async Task TryPublishAsync(Func<Task> publish, string eventName, Guid hostId)
    {
        try
        {
            await publish();
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Failed to publish {EventName} for host {HostId}.", eventName, hostId);
        }
    }
}

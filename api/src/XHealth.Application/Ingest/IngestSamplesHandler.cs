using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XHealth.Application.Abstractions;
using XHealth.Application.Options;
using XHealth.Domain.Alerting;
using XHealth.Domain.Aletring;
using XHealth.Domain.Hosts;
using XHealth.Domain.Metrics;

namespace XHealth.Application.Ingest;

public sealed class IngestSamplesHandler(
    IUnitOfWork unitOfWork,
    IHostRepository hosts,
    ISampleStore samples,
    IHostStatusStore hostStatuses,
    IAlertRuleStore alertRules,
    IAlertStateStore alertStates,
    IRealtimePublisher realtimePublisher,
    TimeProvider timeProvider,
    IOptions<IngestOptions> ingestOptions,
    IOptions<RetentionOptions> retentionOptions,
    ILogger<IngestSamplesHandler> logger)
{
    public async Task<IngestOutcome> HandleAsync(
        IngestSamplesCommand command,
        CancellationToken cancellationToken = default)
    {
        if (command.Samples.Count == 0)
        {
            return new IngestOutcome.InvalidBatch("The sample batch must not be empty.");
        }

        if (command.Samples.Count > ingestOptions.Value.MaxSamplesPerRequest)
        {
            return new IngestOutcome.InvalidBatch("The sample batch exceeds the configured limit.");
        }

        var host = await hosts.FindByIdAsync(command.HostId, cancellationToken);
        if (host is null || !host.Enabled)
        {
            return new IngestOutcome.HostNotFoundOrDisabled();
        }

        var agentIds = command.Samples.Select(sample => sample.AgentId).Distinct(StringComparer.Ordinal).ToArray();
        if (agentIds.Length != 1
            || string.IsNullOrWhiteSpace(agentIds[0])
            || (host.AgentId is not null && !string.Equals(host.AgentId, agentIds[0], StringComparison.Ordinal)))
        {
            return new IngestOutcome.AgentIdMismatch();
        }

        var now = timeProvider.GetUtcNow();
        var validSamples = command.Samples
            .Where(sample => IngestRules.IsValidSample(sample, now, ingestOptions.Value, retentionOptions.Value))
            .OrderBy(sample => sample.Ts)
            .ToArray();
        var rejected = command.Samples.Count - validSamples.Length;

        if (validSamples.Length == 0)
        {
            return new IngestOutcome.Processed(0, 0, rejected);
        }

        await unitOfWork.BeginTransactionAsync(cancellationToken);
        var openedAlerts = new List<Alert>();
        var resolvedAlerts = new List<Alert>();
        var recoveredOnline = false;
        HostStatus? latestStatus = null;
        int accepted;
        int duplicates;

        try
        {
            await unitOfWork.AcquireHostLockAsync(host.Id, cancellationToken);

            if (host.AgentId is null)
            {
                await hosts.BindAgentIdAsync(host.Id, agentIds[0], cancellationToken);
            }

            var latestStatic = validSamples
                .Where(sample => sample.Static is not null)
                .Select(sample => sample.Static!)
                .LastOrDefault();
            var hostStatic = latestStatic is null
                ? await hosts.GetStaticAsync(host.Id, cancellationToken)
                : latestStatic with { HostId = host.Id, UpdatedAt = now };

            if (latestStatic is not null)
            {
                await hosts.UpsertStaticAsync(hostStatic!, cancellationToken);
            }

            var domainSamples = validSamples.Select(sample => IngestRules.ToSample(host.Id, sample)).ToArray();
            var newTimestamps = await samples.InsertSamplesAsync(host.Id, domainSamples, cancellationToken);
            accepted = newTimestamps.Count;
            duplicates = validSamples.Length - accepted;

            await samples.InsertDiskSamplesAsync(
                host.Id,
                validSamples.SelectMany(sample => IngestRules.ToDiskSamples(host.Id, sample)).ToArray(),
                cancellationToken);
            await samples.InsertProcessSnapshotsAsync(
                host.Id,
                validSamples.Select(sample => IngestRules.ToProcessSnapshot(host.Id, sample)).ToArray(),
                cancellationToken);

            var newest = validSamples[^1];
            latestStatus = new HostStatus(
                host.Id,
                now,
                newest.Ts,
                newest.CpuPct,
                newest.RamPct,
                IngestRules.ToDiskSamples(host.Id, newest),
                IngestRules.ToProcessSnapshot(host.Id, newest));
            await hostStatuses.UpsertMonotonicAsync(latestStatus, cancellationToken);

            var globalRules = await alertRules.GetGlobalRulesAsync(cancellationToken);
            var hostRules = await alertRules.GetRulesForHostAsync(host.Id, cancellationToken);
            var states = (await alertStates.GetStatesForHostAsync(host.Id, cancellationToken))
                .ToDictionary(state => (state.Metric, state.Subject));

            if (states.TryGetValue((MetricKind.HostDown, string.Empty), out var downState)
                && downState.Status == AlertStatus.Firing)
            {
                if (downState.AlertId is not null)
                {
                    await alertStates.CloseAlertAsync(
                        downState.AlertId.Value, now, suppressResolveNotification: false, cancellationToken);
                    var alert = await GetClosedAlertAsync(
                        downState.AlertId.Value, host.Id, cancellationToken);
                    if (alert is not null)
                    {
                        resolvedAlerts.Add(alert);
                    }
                }

                states[(MetricKind.HostDown, string.Empty)] = downState with
                {
                    Status = AlertStatus.Ok,
                    BreachCount = 0,
                    LastTs = newest.Ts,
                    AlertId = null
                };
                await alertStates.UpsertStateAsync(states[(MetricKind.HostDown, string.Empty)], cancellationToken);
                recoveredOnline = true;
            }

            var metricsRules = ResolveRules(globalRules, hostRules, hostStatic, host.Id);
            foreach (var sample in validSamples.Where(sample => newTimestamps.Contains(sample.Ts)))
            {
                await EvaluateMetricAsync(
                    host.Id, MetricKind.Cpu, string.Empty, sample.CpuPct, sample.Ts,
                    metricsRules[MetricKind.Cpu], states, openedAlerts, resolvedAlerts, now, cancellationToken);
                await EvaluateMetricAsync(
                    host.Id, MetricKind.Ram, string.Empty, sample.RamPct, sample.Ts,
                    metricsRules[MetricKind.Ram], states, openedAlerts, resolvedAlerts, now, cancellationToken);

                foreach (var disk in sample.Disks)
                {
                    await EvaluateMetricAsync(
                        host.Id, MetricKind.Disk, disk.Mount, disk.Pct, sample.Ts,
                        metricsRules[MetricKind.Disk], states, openedAlerts, resolvedAlerts, now, cancellationToken);
                }
            }

            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }

        await PublishBestEffortAsync(
            host.Id, latestStatus!, recoveredOnline, openedAlerts, resolvedAlerts, cancellationToken);
        return new IngestOutcome.Processed(accepted, duplicates, rejected);
    }

    private static Dictionary<MetricKind, EffectiveRule> ResolveRules(
        IReadOnlyList<AlertRule> globalRules,
        IReadOnlyList<AlertRule> hostRules,
        HostStatic? hostStatic,
        Guid hostId)
    {
        var staticInfo = hostStatic ?? new HostStatic(
            hostId, string.Empty, string.Empty, string.Empty, string.Empty, 0, 0, string.Empty,
            string.Empty, null, null, null, DateTimeOffset.UnixEpoch);
        return new[] { MetricKind.Cpu, MetricKind.Ram, MetricKind.Disk }
            .ToDictionary(
                metric => metric,
                metric => TresholdResolver.Resolve(
                    metric,
                    hostRules.FirstOrDefault(rule => rule.Metric == metric),
                    globalRules.FirstOrDefault(rule => rule.Metric == metric),
                    staticInfo));
    }

    private async Task EvaluateMetricAsync(
        Guid hostId,
        MetricKind metric,
        string subject,
        double? value,
        DateTimeOffset timestamp,
        EffectiveRule rule,
        IDictionary<(MetricKind Metric, string Subject), AlertState> states,
        ICollection<Alert> openedAlerts,
        ICollection<Alert> resolvedAlerts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var key = (metric, subject);
        var state = states.TryGetValue(key, out var current)
            ? current
            : AlertState.Initial(hostId, metric, subject);
        var (nextState, transition) = AlertEvaluator.Evaluate(state, value, timestamp, rule);
        if (transition is null)
        {
            if (state.Status == AlertStatus.Firing && value is not null && state.AlertId is not null)
            {
                await alertStates.UpdatePeakValueAsync(state.AlertId.Value, value.Value, cancellationToken);
            }

            if (!ReferenceEquals(nextState, state))
            {
                states[key] = nextState;
                await alertStates.UpsertStateAsync(nextState, cancellationToken);
            }

            return;
        }

        if (transition is AlertTransition.Opened opened)
        {
            var isBackfill = now - timestamp > TimeSpan.FromMinutes(ingestOptions.Value.BackfillWindowMinutes);
            var inCooldown = state.LastNotifiedAt is not null
                && now - state.LastNotifiedAt.Value < TimeSpan.FromSeconds(rule.CooldownSeconds);
            var notifyStatus = isBackfill || inCooldown ? NotifyStatus.Supressed : NotifyStatus.Pending;
            var alert = await alertStates.OpenAlertAsync(
                new Alert(
                    0, hostId, metric, subject, opened.Timestamp, null, opened.Treshold, opened.Value,
                    isBackfill, notifyStatus, NotifyStatus.None, 0, null, null),
                cancellationToken);
            nextState = nextState with
            {
                AlertId = alert.Id,
                LastNotifiedAt = notifyStatus == NotifyStatus.Pending ? now : state.LastNotifiedAt
            };
            if (!isBackfill)
            {
                openedAlerts.Add(alert);
            }
        }
        else if (transition is AlertTransition.Resolved resolved)
        {
            if (state.AlertId is not null)
            {
                var existingAlert = await GetClosedAlertAsync(
                    state.AlertId.Value, hostId, cancellationToken);
                var isBackfill = now - timestamp > TimeSpan.FromMinutes(ingestOptions.Value.BackfillWindowMinutes);
                var suppress = isBackfill
                    || existingAlert?.OpenNotify is NotifyStatus.Supressed or NotifyStatus.None;
                await alertStates.CloseAlertAsync(state.AlertId.Value, resolved.Timestamp, suppress, cancellationToken);
                if (!isBackfill && existingAlert is not null)
                {
                    resolvedAlerts.Add(existingAlert with { ResolvedAt = resolved.Timestamp });
                }
            }
        }

        states[key] = nextState;
        await alertStates.UpsertStateAsync(nextState, cancellationToken);
    }

    private async Task<Alert?> GetClosedAlertAsync(
        long alertId,
        Guid hostId,
        CancellationToken cancellationToken)
    {
        var alerts = await alertStates.GetAlertsAsync(new AlertQuery(HostId: hostId), cancellationToken);
        return alerts.FirstOrDefault(alert => alert.Id == alertId);
    }

    private async Task PublishBestEffortAsync(
        Guid hostId,
        HostStatus status,
        bool recoveredOnline,
        IReadOnlyList<Alert> openedAlerts,
        IReadOnlyList<Alert> resolvedAlerts,
        CancellationToken cancellationToken)
    {
        await TryPublishAsync(
            () => realtimePublisher.PublishSampleAsync(hostId, status, cancellationToken),
            "sample", hostId);
        if (recoveredOnline)
        {
            await TryPublishAsync(
                () => realtimePublisher.PublishHostOnlineAsync(hostId, cancellationToken),
                "host online", hostId);
        }

        foreach (var alert in openedAlerts)
        {
            await TryPublishAsync(
                () => realtimePublisher.PublishAlertOpenedAsync(alert, cancellationToken),
                "alert opened", hostId);
        }

        foreach (var alert in resolvedAlerts)
        {
            await TryPublishAsync(
                () => realtimePublisher.PublishAlertResolvedAsync(alert, cancellationToken),
                "alert resolved", hostId);
        }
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

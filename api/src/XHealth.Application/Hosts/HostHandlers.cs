using XHealth.Application.Abstractions;
using XHealth.Domain.Alerting;
using XHealth.Domain.Hosts;

namespace XHealth.Application.Hosts;

public sealed record ProvisionHostCommand(string Name);
public sealed record ProvisionedHost(Host Host, string ApiKey);
public sealed record HostDetail(
    Host Host,
    HostStatic? Static,
    HostStatus? Status,
    IReadOnlyList<EffectiveRule> EffectiveRules);

public sealed class ProvisionHostHandler(
    IHostRepository hosts,
    IApiKeyHasher apiKeyHasher,
    TimeProvider timeProvider)
{
    public async Task<ProvisionedHost> HandleAsync(
        ProvisionHostCommand command,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
        {
            throw new ArgumentException("A host name is required.", nameof(command));
        }

        var key = apiKeyHasher.Generate();
        var host = new Host(
            Guid.NewGuid(),
            command.Name.Trim(),
            null,
            key.Prefix,
            key.Hash,
            true,
            timeProvider.GetUtcNow());
        await hosts.CreateAsync(host, cancellationToken);
        return new ProvisionedHost(host, key.PlainText);
    }
}

public sealed class GetHostsOverviewHandler(IHostStatusStore hostStatuses)
{
    public Task<IReadOnlyList<HostOverviewItem>> HandleAsync(
        CancellationToken cancellationToken = default) =>
        hostStatuses.GetOverviewAsync(cancellationToken);
}

public sealed class GetHostDetailHandler(
    IHostRepository hosts,
    IHostStatusStore hostStatuses,
    IAlertRuleStore alertRules)
{
    public async Task<HostDetail?> HandleAsync(
        Guid hostId,
        CancellationToken cancellationToken = default)
    {
        var host = await hosts.FindByIdAsync(hostId, cancellationToken);
        if (host is null)
        {
            return null;
        }

        var hostStatic = await hosts.GetStaticAsync(hostId, cancellationToken);
        var globalRules = await alertRules.GetGlobalRulesAsync(cancellationToken);
        var hostRules = await alertRules.GetRulesForHostAsync(hostId, cancellationToken);
        var staticInfo = hostStatic ?? new HostStatic(
            hostId, string.Empty, string.Empty, string.Empty, string.Empty, 0, 0, string.Empty,
            string.Empty, null, null, null, DateTimeOffset.UnixEpoch);
        var effectiveRules = Enum.GetValues<MetricKind>()
            .Select(metric => TresholdResolver.Resolve(
                metric,
                hostRules.FirstOrDefault(rule => rule.Metric == metric),
                globalRules.FirstOrDefault(rule => rule.Metric == metric),
                staticInfo))
            .ToArray();

        return new HostDetail(
            host,
            hostStatic,
            await hostStatuses.GetByHostIdAsync(hostId, cancellationToken),
            effectiveRules);
    }
}

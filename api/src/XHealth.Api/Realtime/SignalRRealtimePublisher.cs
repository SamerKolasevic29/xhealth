using Microsoft.AspNetCore.SignalR;
using XHealth.Application.Abstractions;
using XHealth.Domain.Alerting;

namespace XHealth.Api.Realtime;

public sealed class SignalRRealtimePublisher(IHubContext<MetricsHub> hubContext) : IRealtimePublisher
{
    public Task PublishSampleAsync(
        Guid hostId,
        HostStatus status,
        CancellationToken cancellationToken) =>
        PublishToHostAndOverviewAsync("sample", hostId, new { hostId, status }, cancellationToken);

    public Task PublishAlertOpenedAsync(Alert alert, CancellationToken cancellationToken) =>
        PublishToHostAndOverviewAsync("alertOpened", alert.HostId, alert, cancellationToken);

    public Task PublishAlertResolvedAsync(Alert alert, CancellationToken cancellationToken) =>
        PublishToHostAndOverviewAsync("alertResolved", alert.HostId, alert, cancellationToken);

    public Task PublishHostOfflineAsync(Guid hostId, CancellationToken cancellationToken) =>
        PublishToHostAndOverviewAsync("hostOffline", hostId, new { hostId }, cancellationToken);

    public Task PublishHostOnlineAsync(Guid hostId, CancellationToken cancellationToken) =>
        PublishToHostAndOverviewAsync("hostOnline", hostId, new { hostId }, cancellationToken);

    private Task PublishToHostAndOverviewAsync<T>(
        string eventName,
        Guid hostId,
        T payload,
        CancellationToken cancellationToken) =>
        Task.WhenAll(
            hubContext.Clients.Group("overview").SendAsync(eventName, payload, cancellationToken),
            hubContext.Clients.Group(MetricsHub.HostGroup(hostId)).SendAsync(
                eventName, payload, cancellationToken));
}

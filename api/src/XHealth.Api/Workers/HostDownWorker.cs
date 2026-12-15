using XHealth.Application.Monitoring;

namespace XHealth.Api.Workers;

public sealed class HostDownWorker(IServiceScopeFactory scopeFactory, ILogger<HostDownWorker> logger)
    : PeriodicHandlerWorker<CheckHostsDownHandler>(
        scopeFactory,
        logger,
        TimeSpan.FromSeconds(15),
        static (handler, cancellationToken) => handler.HandleAsync(cancellationToken));

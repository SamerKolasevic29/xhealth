using XHealth.Application.Maintenance;

namespace XHealth.Api.Workers;

public sealed class PartitionMaintenanceWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<PartitionMaintenanceWorker> logger)
    : PeriodicHandlerWorker<MaintainPartitionsHandler>(
        scopeFactory,
        logger,
        TimeSpan.FromHours(6),
        static (handler, cancellationToken) => handler.HandleAsync(cancellationToken));

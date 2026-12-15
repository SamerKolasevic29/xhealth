using XHealth.Application.Notifications;

namespace XHealth.Api.Workers;

public sealed class NotificationWorker(IServiceScopeFactory scopeFactory, ILogger<NotificationWorker> logger)
    : PeriodicHandlerWorker<DispatchPendingNotificationsHandler>(
        scopeFactory,
        logger,
        TimeSpan.FromSeconds(5),
        static (handler, cancellationToken) => handler.HandleAsync(cancellationToken));

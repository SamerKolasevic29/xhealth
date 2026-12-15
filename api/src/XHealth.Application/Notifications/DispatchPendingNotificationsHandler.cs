using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XHealth.Application.Abstractions;
using XHealth.Application.Options;
using XHealth.Domain.Alerting;

namespace XHealth.Application.Notifications;

public sealed class DispatchPendingNotificationsHandler(
    IUnitOfWork unitOfWork,
    INotificationOutbox outbox,
    IEnumerable<INotificationChannel> notificationChannels,
    IOptions<AlertingOptions> options,
    ILogger<DispatchPendingNotificationsHandler> logger)
{
    public async Task HandleAsync(CancellationToken cancellationToken = default)
    {
        await unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var pending = await outbox.ClaimPendingAsync(20, cancellationToken);
            var channels = await outbox.GetEnabledChannelsAsync(cancellationToken);
            var channelsByKind = notificationChannels.ToDictionary(channel => channel.Kind, StringComparer.Ordinal);

            foreach (var notification in pending)
            {
                var matchingChannels = channels
                    .Where(channel => channelsByKind.ContainsKey(channel.Kind))
                    .ToArray();
                foreach (var eventKind in GetPendingEvents(notification))
                {
                    if (matchingChannels.Length == 0)
                    {
                        logger.LogWarning(
                            "Alert {AlertId} has a pending {EventKind} notification but no matching enabled channels.",
                            notification.Payload.AlertId, eventKind);
                        continue;
                    }

                    try
                    {
                        foreach (var channel in matchingChannels)
                        {
                            await channelsByKind[channel.Kind].SendAsync(
                                channel,
                                notification.Payload with { EventKind = eventKind },
                                cancellationToken);
                        }

                        await outbox.MarkSentAsync(notification, eventKind, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        logger.LogWarning(
                            exception,
                            "Failed to dispatch {EventKind} notification for alert {AlertId}.",
                            eventKind, notification.Payload.AlertId);
                        await outbox.RecordFailureAsync(
                            notification, eventKind, options.Value.NotificationMaxAttempts, cancellationToken);
                    }
                }
            }

            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static IEnumerable<NotificationEventKind> GetPendingEvents(PendingNotification notification)
    {
        if (notification.OpenNotify == NotifyStatus.Pending)
        {
            yield return NotificationEventKind.Opened;
        }

        if (notification.ResolveNotify == NotifyStatus.Pending)
        {
            yield return NotificationEventKind.Resolved;
        }
    }
}

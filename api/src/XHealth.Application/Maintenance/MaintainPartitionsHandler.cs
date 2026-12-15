using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XHealth.Application.Abstractions;
using XHealth.Application.Options;

namespace XHealth.Application.Maintenance;

public sealed class MaintainPartitionsHandler(
    IUnitOfWork unitOfWork,
    IPartitionMaintainer partitionMaintainer,
    IAlertStateStore alertStates,
    TimeProvider timeProvider,
    IOptions<RetentionOptions> options,
    ILogger<MaintainPartitionsHandler> logger)
{
    private const long WorkerLockKey = 700002;

    public async Task HandleAsync(CancellationToken cancellationToken = default)
    {
        await unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            if (!await unitOfWork.TryAcquireWorkerLockAsync(WorkerLockKey, cancellationToken))
            {
                await unitOfWork.RollbackAsync(cancellationToken);
                return;
            }

            var todayUtc = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
            var fromDate = todayUtc.AddDays(-1);
            var days = options.Value.PartitionsAheadDays + 2;
            var tables = new[]
            {
                (Name: "samples", RetentionDays: options.Value.SamplesDays),
                (Name: "disk_samples", RetentionDays: options.Value.DiskSamplesDays),
                (Name: "process_snapshots", RetentionDays: options.Value.ProcessSnapshotsDays)
            };

            foreach (var table in tables)
            {
                await partitionMaintainer.EnsurePartitionsAsync(
                    table.Name, fromDate, days, cancellationToken);
                await partitionMaintainer.DropOldPartitionsAsync(
                    table.Name, table.RetentionDays, cancellationToken);
                var defaultRows = await partitionMaintainer.CountDefaultPartitionRowsAsync(
                    table.Name, cancellationToken);
                if (defaultRows > 0)
                {
                    logger.LogWarning(
                        "Default partition for {TableName} contains {RowCount} rows.",
                        table.Name, defaultRows);
                }
            }

            await alertStates.CleanupStaleMountStatesAsync(
                options.Value.StaleMountStateDays, cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}

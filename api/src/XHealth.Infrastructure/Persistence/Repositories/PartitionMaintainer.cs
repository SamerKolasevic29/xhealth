using Dapper;
using XHealth.Application.Abstractions;
using XHealth.Infrastructure.Persistence;

namespace XHealth.Infrastructure.Persistence.Repositories;

public sealed class PartitionMaintainer(DbSession dbSession) : IPartitionMaintainer
{
    private static readonly HashSet<string> AllowedTables =
        ["samples", "disk_samples", "process_snapshots"];

    public async Task<int> EnsurePartitionsAsync(
        string tableName,
        DateOnly fromDate,
        int days,
        CancellationToken cancellationToken)
    {
        ValidateTableName(tableName);
        if (days < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(days));
        }

        const string sql = """
            SELECT ensure_partitions(@table_name::regclass, @from_date, @days);
            """;
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            sql,
            new { table_name = tableName, from_date = fromDate, days },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    public async Task<int> DropOldPartitionsAsync(
        string tableName,
        int keepDays,
        CancellationToken cancellationToken)
    {
        ValidateTableName(tableName);
        if (keepDays < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(keepDays));
        }

        const string sql = """
            SELECT drop_old_partitions(@table_name::regclass, @keep_days);
            """;
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            sql,
            new { table_name = tableName, keep_days = keepDays },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    public async Task<long> CountDefaultPartitionRowsAsync(
        string tableName,
        CancellationToken cancellationToken)
    {
        ValidateTableName(tableName);
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            $"SELECT count(*) FROM {tableName}_default;",
            transaction: dbSession.Transaction,
            cancellationToken: cancellationToken));
    }

    private static void ValidateTableName(string tableName)
    {
        if (!AllowedTables.Contains(tableName))
        {
            throw new ArgumentOutOfRangeException(nameof(tableName), tableName, "Unsupported partitioned table.");
        }
    }
}

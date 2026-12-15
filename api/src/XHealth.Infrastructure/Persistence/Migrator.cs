using System.Reflection;
using Dapper;
using DbUp;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace XHealth.Infrastructure.Persistence;

public sealed class Migrator(
    NpgsqlDataSource dataSource,
    string connectionString,
    ILogger<Migrator> logger)
{
    private const long MigrationLockKey = 700000;

    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_lock(@key);",
            new { key = MigrationLockKey },
            cancellationToken: cancellationToken));

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = DeployChanges.To
                .PostgresqlDatabase(connectionString)
                .WithScriptsEmbeddedInAssembly(
                    Assembly.GetExecutingAssembly(),
                    name => name.Contains(".Persistence.Migrations.", StringComparison.Ordinal))
                .LogToConsole()
                .Build()
                .PerformUpgrade();

            if (!result.Successful)
            {
                logger.LogError(result.Error, "Database migration failed.");
                throw new InvalidOperationException("Database migration failed.", result.Error);
            }
        }
        finally
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT pg_advisory_unlock(@key);",
                new { key = MigrationLockKey },
                cancellationToken: CancellationToken.None));
        }
    }
}

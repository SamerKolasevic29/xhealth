using System.Text.Json;
using Dapper;
using XHealth.Application.Abstractions;
using XHealth.Infrastructure.Persistence;
using XHealth.Infrastructure.Security;

namespace XHealth.Infrastructure.Persistence.Repositories;

public sealed class NotificationChannelStore(DbSession dbSession, ISecretProtector secretProtector) :
    INotificationChannelStore
{
    private const string GetAllSql = """
        SELECT id, kind, name, config->>'protected' AS protected_config, enabled, created_at
        FROM notification_channels
        ORDER BY id;
        """;

    private const string GetByIdSql = """
        SELECT id, kind, name, config->>'protected' AS protected_config, enabled, created_at
        FROM notification_channels
        WHERE id = @id;
        """;

    private const string CreateSql = """
        INSERT INTO notification_channels (kind, name, config, enabled)
        VALUES (@Kind, @Name, jsonb_build_object('protected', @ProtectedConfig), @Enabled)
        RETURNING id, kind, name, config->>'protected' AS protected_config, enabled, created_at;
        """;

    private const string UpdateSql = """
        UPDATE notification_channels
        SET kind = @Kind,
            name = @Name,
            config = jsonb_build_object('protected', @ProtectedConfig),
            enabled = @Enabled
        WHERE id = @id
        RETURNING id, kind, name, config->>'protected' AS protected_config, enabled, created_at;
        """;

    private const string DeleteSql = """
        DELETE FROM notification_channels
        WHERE id = @id;
        """;

    public async Task<IReadOnlyList<NotificationChannel>> GetAllAsync(CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<NotificationChannelRow>(new CommandDefinition(
            GetAllSql,
            transaction: dbSession.Transaction,
            cancellationToken: cancellationToken));
        return rows.Select(Map).ToArray();
    }

    public async Task<NotificationChannel?> GetByIdAsync(long id, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<NotificationChannelRow>(new CommandDefinition(
            GetByIdSql,
            new { id },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return row is null ? null : Map(row);
    }

    public async Task<NotificationChannel> CreateAsync(
        NotificationChannelWrite channel,
        CancellationToken cancellationToken)
    {
        Validate(channel);
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleAsync<NotificationChannelRow>(new CommandDefinition(
            CreateSql,
            new
            {
                channel.Kind,
                channel.Name,
                ProtectedConfig = secretProtector.Protect(channel.Config),
                channel.Enabled
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return Map(row);
    }

    public async Task<NotificationChannel?> UpdateAsync(
        long id,
        NotificationChannelWrite channel,
        CancellationToken cancellationToken)
    {
        Validate(channel);
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<NotificationChannelRow>(new CommandDefinition(
            UpdateSql,
            new
            {
                id,
                channel.Kind,
                channel.Name,
                ProtectedConfig = secretProtector.Protect(channel.Config),
                channel.Enabled
            },
            dbSession.Transaction,
            cancellationToken: cancellationToken));
        return row is null ? null : Map(row);
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken cancellationToken)
    {
        var connection = await dbSession.GetConnectionAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(
            DeleteSql,
            new { id },
            dbSession.Transaction,
            cancellationToken: cancellationToken)) == 1;
    }

    private NotificationChannel Map(NotificationChannelRow row) =>
        new(row.Id, row.Kind, row.Name, secretProtector.Unprotect(row.ProtectedConfig), row.Enabled, row.CreatedAt);

    private static void Validate(NotificationChannelWrite channel)
    {
        if (channel.Kind is not ("webhook" or "email" or "telegram"))
        {
            throw new ArgumentOutOfRangeException(nameof(channel), "Unsupported notification channel kind.");
        }

        if (string.IsNullOrWhiteSpace(channel.Name))
        {
            throw new ArgumentException("A notification channel name is required.", nameof(channel));
        }

        using var _ = JsonDocument.Parse(channel.Config);
    }

    private sealed record NotificationChannelRow(
        long Id,
        string Kind,
        string Name,
        string ProtectedConfig,
        bool Enabled,
        DateTimeOffset CreatedAt);
}

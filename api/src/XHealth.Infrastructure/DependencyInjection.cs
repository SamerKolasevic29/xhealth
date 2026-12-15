using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using XHealth.Application.Abstractions;
using XHealth.Infrastructure.Notifications;
using XHealth.Infrastructure.Persistence;
using XHealth.Infrastructure.Persistence.Repositories;
using XHealth.Infrastructure.Security;

namespace XHealth.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddXHealthInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddXHealthDatabase(configuration);
        services.AddDataProtection();
        services.AddScoped<Migrator>(provider =>
        {
            var settings = provider.GetRequiredService<DatabaseConnectionSettings>();
            return new Migrator(
                provider.GetRequiredService<NpgsqlDataSource>(),
                settings.ConnectionString,
                provider.GetRequiredService<ILogger<Migrator>>());
        });

        services.AddScoped<IHostRepository, HostRepository>();
        services.AddScoped<ISampleStore, SampleStore>();
        services.AddScoped<IHostStatusStore, HostStatusStore>();
        services.AddScoped<IAlertRuleStore, AlertRuleStore>();
        services.AddScoped<IAlertStateStore, AlertStateStore>();
        services.AddScoped<IMetricsReader, MetricsReader>();
        services.AddScoped<INotificationOutbox, NotificationOutbox>();
        services.AddScoped<INotificationChannelStore, NotificationChannelStore>();
        services.AddScoped<IPartitionMaintainer, PartitionMaintainer>();

        services.AddSingleton<IApiKeyHasher, ApiKeyHasher>();
        services.AddSingleton<ISecretProtector, SecretProtector>();
        services.AddHttpClient(WebhookChannel.ClientName)
            .AddStandardResilienceHandler();
        services.AddSingleton<INotificationChannel, WebhookChannel>();
        return services;
    }
}

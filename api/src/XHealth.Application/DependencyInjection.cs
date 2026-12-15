using Microsoft.Extensions.DependencyInjection;
using XHealth.Application.Alerts;
using XHealth.Application.Hosts;
using XHealth.Application.Ingest;
using XHealth.Application.Maintenance;
using XHealth.Application.Metrics;
using XHealth.Application.Monitoring;
using XHealth.Application.Notifications;
using XHealth.Application.Options;

namespace XHealth.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddXHealthApplication(
        this IServiceCollection services)
    {
        services.AddOptions<IngestOptions>();
        services.AddOptions<RetentionOptions>();
        services.AddOptions<AlertingOptions>();
        services.AddSingleton(TimeProvider.System);

        services.AddScoped<IngestSamplesHandler>();
        services.AddScoped<CheckHostsDownHandler>();
        services.AddScoped<DispatchPendingNotificationsHandler>();
        services.AddScoped<MaintainPartitionsHandler>();
        services.AddScoped<ProvisionHostHandler>();
        services.AddScoped<GetHostsOverviewHandler>();
        services.AddScoped<GetHostDetailHandler>();
        services.AddScoped<GetMetricsHandler>();
        services.AddScoped<GetProcessesHandler>();
        services.AddScoped<GetAlertsHandler>();
        services.AddScoped<GetAlertRulesHandler>();
        services.AddScoped<UpsertAlertRuleHandler>();
        services.AddScoped<GetNotificationChannelsHandler>();
        services.AddScoped<GetNotificationChannelHandler>();
        services.AddScoped<CreateNotificationChannelHandler>();
        services.AddScoped<UpdateNotificationChannelHandler>();
        services.AddScoped<DeleteNotificationChannelHandler>();
        return services;
    }
}

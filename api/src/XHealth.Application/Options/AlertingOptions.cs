namespace XHealth.Application.Options;

public sealed class AlertingOptions
{
    public const string SectionName = "Alerting";

    public int HostDownDefaultSeconds { get; set; } = 120;
    public int NotificationMaxAttempts { get; set; } = 5;
}

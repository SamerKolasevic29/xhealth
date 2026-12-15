using System.Text.Json;
using System.Text.Json.Serialization;
using XHealth.Domain.Alerting;
using XHealth.Domain.Metrics;

namespace XHealth.Infrastructure.Persistence.Repositories;

internal static class DatabaseMapping
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public static string MetricToDatabase(MetricKind metric) => metric switch
    {
        MetricKind.Cpu => "cpu",
        MetricKind.Ram => "ram",
        MetricKind.Disk => "disk",
        MetricKind.HostDown => "host_down",
        _ => throw new ArgumentOutOfRangeException(nameof(metric), metric, null)
    };

    public static MetricKind MetricFromDatabase(string metric) => metric switch
    {
        "cpu" => MetricKind.Cpu,
        "ram" => MetricKind.Ram,
        "disk" => MetricKind.Disk,
        "host_down" => MetricKind.HostDown,
        _ => throw new InvalidDataException($"Unknown metric stored in PostgreSQL: {metric}.")
    };

    public static string AlertStatusToDatabase(AlertStatus status) => status switch
    {
        AlertStatus.Ok => "ok",
        AlertStatus.Firing => "firing",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    public static AlertStatus AlertStatusFromDatabase(string status) => status switch
    {
        "ok" => AlertStatus.Ok,
        "firing" => AlertStatus.Firing,
        _ => throw new InvalidDataException($"Unknown alert state stored in PostgreSQL: {status}.")
    };

    public static string NotifyStatusToDatabase(NotifyStatus status) => status switch
    {
        NotifyStatus.None => "none",
        NotifyStatus.Pending => "pending",
        NotifyStatus.Sent => "sent",
        NotifyStatus.Supressed => "suppressed",
        NotifyStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    public static NotifyStatus NotifyStatusFromDatabase(string status) => status switch
    {
        "none" => NotifyStatus.None,
        "pending" => NotifyStatus.Pending,
        "sent" => NotifyStatus.Sent,
        "suppressed" => NotifyStatus.Supressed,
        "failed" => NotifyStatus.Failed,
        _ => throw new InvalidDataException($"Unknown notification state stored in PostgreSQL: {status}.")
    };

    public static ProcessSnapshot? DeserializeProcesses(
        Guid hostId,
        DateTimeOffset timestamp,
        string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var data = JsonSerializer.Deserialize<ProcessData>(json, JsonOptions);
        return data is null
            ? null
            : new ProcessSnapshot(
                hostId,
                timestamp,
                data.TopCpu ?? Array.Empty<ProcessInfo>(),
                data.TopMem ?? Array.Empty<ProcessInfo>());
    }

    internal sealed record ProcessData(
        [property: JsonPropertyName("top_cpu")] IReadOnlyList<ProcessInfo>? TopCpu,
        [property: JsonPropertyName("top_mem")] IReadOnlyList<ProcessInfo>? TopMem);
}

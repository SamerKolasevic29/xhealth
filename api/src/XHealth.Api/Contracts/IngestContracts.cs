using System.Text.Json;
using System.Text.Json.Serialization;
using XHealth.Application.Ingest;
using XHealth.Domain.Hosts;
using XHealth.Domain.Metrics;

namespace XHealth.Api.Contracts;

public sealed class IngestSampleContract
{
    [JsonPropertyName("schema")]
    public int Schema { get; init; }

    [JsonPropertyName("host_id")]
    public string? HostId { get; init; }

    [JsonPropertyName("ts")]
    public long Timestamp { get; init; }

    [JsonPropertyName("agent_version")]
    public string? AgentVersion { get; init; }

    [JsonPropertyName("static")]
    public HostStaticContract? Static { get; init; }

    [JsonPropertyName("cpu")]
    public CpuContract? Cpu { get; init; }

    [JsonPropertyName("ram")]
    public RamContract? Ram { get; init; }

    [JsonPropertyName("disks")]
    public List<DiskContract>? Disks { get; init; } = [];

    [JsonPropertyName("top_cpu")]
    public List<ProcessContract>? TopCpu { get; init; } = [];

    [JsonPropertyName("top_mem")]
    public List<ProcessContract>? TopMem { get; init; } = [];

    public IngestSample ToApplication(Guid authenticatedHostId)
    {
        if (Schema != 1)
        {
            throw new InvalidDataException("Unsupported ingest schema.");
        }

        var agentId = Required(HostId, "host_id");
        var agentVersion = Static is null
            ? AgentVersion ?? string.Empty
            : Required(AgentVersion, "agent_version");
        if (Cpu is null || Ram is null)
        {
            throw new InvalidDataException("Both cpu and ram objects are required.");
        }

        DateTimeOffset timestamp;
        try
        {
            timestamp = DateTimeOffset.FromUnixTimeSeconds(Timestamp);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new InvalidDataException("The ts value is outside the supported Unix timestamp range.", exception);
        }

        HostStatic? hostStatic = null;
        if (Static is not null)
        {
            hostStatic = new HostStatic(
                authenticatedHostId,
                Required(Static.Hostname, "static.hostname"),
                Required(Static.Distro, "static.distro"),
                Required(Static.Kernel, "static.kernel"),
                Required(Static.CpuModel, "static.cpu_model"),
                Static.Cores,
                Static.RamTotalMb,
                Required(Static.Arch, "static.arch"),
                agentVersion,
                Static.Thresholds?.Cpu,
                Static.Thresholds?.Ram,
                Static.Thresholds?.Disk,
                DateTimeOffset.UnixEpoch);
        }

        return new IngestSample(
            agentId,
            timestamp,
            Cpu.Pct,
            Ram.Pct,
            Ram.UsedMb,
            Ram.AvailMb,
            (Disks ?? []).Select(disk => disk.ToApplication()).ToArray(),
            (TopCpu ?? []).Select(process => process.ToApplication()).ToArray(),
            (TopMem ?? []).Select(process => process.ToApplication()).ToArray(),
            hostStatic);
    }

    public static IngestSampleContract? Deserialize(JsonElement element) =>
        element.Deserialize<IngestSampleContract>(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static string Required(string? value, string fieldName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidDataException($"The {fieldName} field is required.")
            : value;
}

public sealed class CpuContract
{
    [JsonPropertyName("pct")]
    public double? Pct { get; init; }
}

public sealed class RamContract
{
    [JsonPropertyName("used_mb")]
    public int UsedMb { get; init; }

    [JsonPropertyName("avail_mb")]
    public int AvailMb { get; init; }

    [JsonPropertyName("pct")]
    public double Pct { get; init; }
}

public sealed class DiskContract
{
    [JsonPropertyName("mount")]
    public string? Mount { get; init; }

    [JsonPropertyName("device")]
    public string? Device { get; init; }

    [JsonPropertyName("fstype")]
    public string? FsType { get; init; }

    [JsonPropertyName("total_kb")]
    public long TotalKb { get; init; }

    [JsonPropertyName("used_kb")]
    public long UsedKb { get; init; }

    [JsonPropertyName("pct")]
    public int Pct { get; init; }

    public IngestDisk ToApplication() =>
        new(Mount ?? string.Empty, Device ?? string.Empty, FsType ?? string.Empty, TotalKb, UsedKb, Pct);
}

public sealed class ProcessContract
{
    [JsonPropertyName("pid")]
    public int Pid { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("cpu")]
    public double Cpu { get; init; }

    [JsonPropertyName("mem")]
    public double Mem { get; init; }

    [JsonPropertyName("rss_kb")]
    public long RssKb { get; init; }

    public ProcessInfo ToApplication() =>
        new(Pid, Name ?? string.Empty, Cpu, Mem, RssKb);
}

public sealed class HostStaticContract
{
    [JsonPropertyName("hostname")]
    public string? Hostname { get; init; }

    [JsonPropertyName("distro")]
    public string? Distro { get; init; }

    [JsonPropertyName("kernel")]
    public string? Kernel { get; init; }

    [JsonPropertyName("cpu_model")]
    public string? CpuModel { get; init; }

    [JsonPropertyName("cores")]
    public int Cores { get; init; }

    [JsonPropertyName("ram_total_mb")]
    public int RamTotalMb { get; init; }

    [JsonPropertyName("arch")]
    public string? Arch { get; init; }

    [JsonPropertyName("thresholds")]
    public ThresholdsContract? Thresholds { get; init; }
}

public sealed class ThresholdsContract
{
    [JsonPropertyName("cpu")]
    public int? Cpu { get; init; }

    [JsonPropertyName("ram")]
    public int? Ram { get; init; }

    [JsonPropertyName("disk")]
    public int? Disk { get; init; }
}

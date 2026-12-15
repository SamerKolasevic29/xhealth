namespace XHealth.Domain.Hosts;

public sealed record HostStatic (
    Guid HostId,
    string Hostname,
    string Distro,
    string Kernel,
    string CpuModel,
    int Cores,
    int RamTotalMb,
    string Arch,
    string AgentVersion,
    int? AgentCpuAlert,
    int? AgentRamAlert,
    int? AgentDiskAlert,
    DateTimeOffset UpdatedAt);

// record for static values of agent that reads
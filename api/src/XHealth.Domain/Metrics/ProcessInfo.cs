namespace XHealth.Domain.Metrics;

public sealed record ProcessInfo(
    int Pid,
    string Name,
    double Cpu,
    double Mem,
    long RssKb
);

// record for one proces each
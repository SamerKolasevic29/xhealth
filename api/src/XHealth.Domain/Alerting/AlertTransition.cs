namespace XHealth.Domain.Aletring;

public abstract record AlertTransition
{
    private AlertTransition() {}

    public sealed record Opened(
        double Value,
        double Treshold,
        DateTimeOffset Timestamp
    ) : AlertTransition;

    public sealed record Resolved(
        double Value,
        DateTimeOffset Timestamp
    ) : AlertTransition;
}
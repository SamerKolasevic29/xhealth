namespace XHealth.Application.Ingest;

public abstract record IngestOutcome
{
    private IngestOutcome() { }

    public sealed record Processed(int Accepted, int Duplicates, int Rejected) : IngestOutcome;
    public sealed record InvalidBatch(string Reason) : IngestOutcome;
    public sealed record HostNotFoundOrDisabled : IngestOutcome;
    public sealed record AgentIdMismatch : IngestOutcome;
}

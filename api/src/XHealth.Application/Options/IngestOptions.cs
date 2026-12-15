namespace XHealth.Application.Options;

public sealed class IngestOptions
{
    public const string SectionName = "Ingest";

    public int MaxBodyBytes { get; set; } = 2_097_152;
    public int MaxSamplesPerRequest { get; set; } = 1_500;
    public int FutureToleranceSeconds { get; set; } = 300;
    public int BackfillWindowMinutes { get; set; } = 10;
}

namespace XHealth.Application.Options;

public sealed class RetentionOptions
{
    public const string SectionName = "Retention";

    public int SamplesDays { get; set; } = 30;
    public int DiskSamplesDays { get; set; } = 30;
    public int ProcessSnapshotsDays { get; set; } = 7;
    public int PartitionsAheadDays { get; set; } = 7;
    public int StaleMountStateDays { get; set; } = 7;
}

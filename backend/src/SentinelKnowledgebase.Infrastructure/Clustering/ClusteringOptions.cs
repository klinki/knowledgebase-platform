namespace SentinelKnowledgebase.Infrastructure.Clustering;

public class ClusteringOptions
{
    public const string SectionName = "Clustering";
    public int BatchWindowSeconds { get; set; } = 120;
    public int DispatchBatchSize { get; set; } = 250;
    public int JobRecoverySeconds { get; set; } = 300;
}

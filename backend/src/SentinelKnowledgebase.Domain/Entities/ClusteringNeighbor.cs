namespace SentinelKnowledgebase.Domain.Entities;

public class ClusteringNeighbor
{
    public Guid OwnerUserId { get; set; }
    public Guid SourceInsightId { get; set; }
    public Guid TargetInsightId { get; set; }
    public int Rank { get; set; }
    public double Similarity { get; set; }
}

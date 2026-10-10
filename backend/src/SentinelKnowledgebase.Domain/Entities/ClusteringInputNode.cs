namespace SentinelKnowledgebase.Domain.Entities;

public class ClusteringInputNode
{
    public Guid OwnerUserId { get; set; }
    public Guid ProcessedInsightId { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
}

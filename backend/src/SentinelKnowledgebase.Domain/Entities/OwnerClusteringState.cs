namespace SentinelKnowledgebase.Domain.Entities;

public class OwnerClusteringState
{
    public Guid OwnerUserId { get; set; }
    public long RequestedRevision { get; set; }
    public long CompletedRevision { get; set; }
    public long ForceFullRebuildRevision { get; set; }
    public int AlgorithmVersion { get; set; }
    public DateTime? NextUpdateAt { get; set; }
    public DateTime? LastReconciledAt { get; set; }
    public string? PendingJobId { get; set; }
    public DateTime? JobQueuedAt { get; set; }
}

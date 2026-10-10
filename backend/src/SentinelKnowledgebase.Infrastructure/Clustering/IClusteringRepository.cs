using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Infrastructure.Repositories;

namespace SentinelKnowledgebase.Infrastructure.Clustering;

public interface IClusteringRepository
{
    Task<IAsyncDisposable?> TryAcquireOwnerLockAsync(Guid ownerUserId);
    Task<IAsyncDisposable?> TryAcquireMetadataLockAsync(Guid clusterId);
    Task<OwnerClusteringState?> GetStateAsync(Guid ownerUserId);
    Task RequestUpdateAsync(Guid ownerUserId, DateTime now, bool forceFull);
    Task SetPendingJobAsync(Guid ownerUserId, string? jobId, DateTime now);
    Task<IReadOnlyList<Guid>> GetDueOwnersAsync(DateTime now, int take);
    Task<IReadOnlyList<Guid>> GetOwnersPageAsync(Guid? afterOwnerId, int take);
    Task<ClusteringSnapshot?> GetSnapshotAsync(Guid ownerUserId);
    Task CommitSnapshotAsync(ClusteringSnapshot snapshot, IReadOnlyList<ClusteringInputNode> nodes,
        IReadOnlyList<ClusteringNeighbor> neighbors, IReadOnlyList<InsightCluster> clusters, int algorithmVersion, DateTime now);
    Task<IReadOnlyList<InsightCluster>> GetPendingMetadataAsync(int take);
    Task<InsightCluster?> GetMetadataCandidateAsync(Guid clusterId);
    Task SetMetadataJobAsync(Guid clusterId, string expectedHash, string? jobId, DateTime now);
    Task<bool> ApplyMetadataAsync(Guid clusterId, string expectedHash, string title, string? description,
        string keywordsJson, DateTime now);
    Task CompleteMetadataFallbackAsync(Guid clusterId, string expectedHash);
}

public sealed record ClusteringSnapshot(OwnerClusteringState State,
    IReadOnlyList<ProcessedInsightEmbeddingRecord> Records, IReadOnlyList<ClusteringInputNode> Nodes,
    IReadOnlyList<ClusteringNeighbor> Neighbors, IReadOnlyList<InsightCluster> Clusters);

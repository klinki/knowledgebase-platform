using SentinelKnowledgebase.Application.DTOs.Clusters;

namespace SentinelKnowledgebase.Application.Services.Interfaces;

public interface IInsightClusteringService
{
    Task RebuildOwnerClustersAsync(Guid ownerUserId);
    Task RebuildStaleOwnerClustersAsync();
    Task<string> RequestOwnerUpdateAsync(Guid ownerUserId, bool forceFull = false);
    Task DispatchPendingUpdatesAsync();
    Task GenerateClusterMetadataAsync(Guid clusterId, string expectedHash);
    Task<IReadOnlyList<TopicClusterSummaryDto>> GetClusterSummariesAsync(Guid ownerUserId, int take = 5);
    Task<TopicClusterListPageDto> GetClusterListPageAsync(Guid ownerUserId, TopicClusterListQueryDto query);
    Task<TopicClusterDetailDto?> GetClusterDetailAsync(Guid ownerUserId, Guid clusterId, TopicClusterDetailQueryDto query);
}

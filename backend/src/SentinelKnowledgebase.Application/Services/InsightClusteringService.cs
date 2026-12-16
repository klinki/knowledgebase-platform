using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SentinelKnowledgebase.Application.Hangfire;
using SentinelKnowledgebase.Application.Services.Clustering;
using SentinelKnowledgebase.Application.DTOs.Clusters;
using SentinelKnowledgebase.Application.DTOs.Labels;
using SentinelKnowledgebase.Application.Services.Interfaces;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Infrastructure.Repositories;
using SentinelKnowledgebase.Infrastructure.Clustering;

namespace SentinelKnowledgebase.Application.Services;

public class InsightClusteringService : IInsightClusteringService
{
    private const int MinimumInsightCount = 6;
    private const int MinimumClusterSize = 3;
    private const int NeighborLimit = 5;
    private const int SummarySampleSize = 5;
    private const double SimilarityThreshold = 0.72d;
    private const int DefaultDetailPageSize = 20;
    private const string DefaultSortField = "memberCount";
    private const string DefaultSortDirection = "desc";
    private const string DefaultDetailSortField = TopicClusterMemberSortFields.Rank;
    private const string DefaultDetailSortDirection = SortDirections.Asc;
    // The lock may be held briefly by a dispatcher recording this job, or for longer by another run.
    private static readonly TimeSpan LockBusyRetryDelay = TimeSpan.FromSeconds(15);
    private static readonly HashSet<string> StopWords =
    [
        "about", "after", "before", "between", "could", "from", "have", "into", "just", "like",
        "more", "most", "only", "over", "such", "than", "that", "their", "them", "there", "these",
        "they", "this", "what", "when", "where", "which", "while", "with", "would", "your"
    ];

    private readonly IUnitOfWork _unitOfWork;
    private readonly IContentProcessor _contentProcessor;
    private readonly ILogger<InsightClusteringService> _logger;
    private readonly IClusteringRepository _clustering;
    private readonly IBackgroundJobClient _jobs;
    private readonly JobStorage _storage;
    private readonly TimeProvider _clock;
    private readonly ClusteringOptions _options;
    private readonly IConfiguration _configuration;
    private readonly IMonitoringService _monitoring;

    public InsightClusteringService(
        IUnitOfWork unitOfWork,
        IContentProcessor contentProcessor,
        ILogger<InsightClusteringService> logger,
        IClusteringRepository clustering,
        IBackgroundJobClient jobs,
        JobStorage storage,
        TimeProvider clock,
        IOptions<ClusteringOptions> options,
        IConfiguration configuration,
        IMonitoringService monitoring)
    {
        _unitOfWork = unitOfWork;
        _contentProcessor = contentProcessor;
        _logger = logger;
        _clustering = clustering;
        _jobs = jobs;
        _storage = storage;
        _clock = clock;
        _options = options.Value;
        _configuration = configuration;
        _monitoring = monitoring;
    }

    // Retained for jobs already serialized by previous releases.
    public async Task RebuildOwnerClustersAsync(Guid ownerUserId)
    {
        var watch = Stopwatch.StartNew();
        await using var ownerLock = await _clustering.TryAcquireOwnerLockAsync(ownerUserId);
        if (ownerLock == null)
        {
            await RetryOwnerUpdateIfPendingAsync(ownerUserId);
            return;
        }
        if (await _clustering.GetStateAsync(ownerUserId) == null)
            await _clustering.RequestUpdateAsync(ownerUserId, _clock.GetUtcNow().UtcDateTime, false);
        var snapshot = await _clustering.GetSnapshotAsync(ownerUserId);
        if (snapshot == null)
            return;

        var now = _clock.GetUtcNow().UtcDateTime;
        var force = snapshot.State.AlgorithmVersion != IncrementalTopicGraph.AlgorithmVersion
            || snapshot.State.ForceFullRebuildRevision > 0;
        var graph = IncrementalTopicGraph.Update(snapshot.Records, snapshot.Nodes, snapshot.Neighbors, force);
        var clusters = BuildDesiredClusters(snapshot, graph, now);
        await _clustering.CommitSnapshotAsync(snapshot, graph.Nodes, graph.Neighbors, clusters,
            IncrementalTopicGraph.AlgorithmVersion, now);
        var unchanged = graph.ComparisonCount == 0 && graph.Nodes.Count == snapshot.Nodes.Count
            && clusters.All(cluster => snapshot.Clusters.Any(old => old.Id == cluster.Id && old.UpdatedAt == cluster.UpdatedAt));
        var lag = snapshot.State.NextUpdateAt.HasValue
            ? (now - snapshot.State.NextUpdateAt.Value.AddSeconds(-_options.BatchWindowSeconds)).TotalMilliseconds : 0;
        _monitoring.RecordClusteringUpdate(graph.ComparisonCount, graph.UsedFullBuild,
            unchanged ? "unchanged" : "updated", watch.Elapsed.TotalMilliseconds, lag);
        _logger.LogInformation("Cluster update for owner {OwnerUserId}: {InputCount} inputs, {Comparisons} comparisons, {TopicCount} topics, revision {Revision}.",
            ownerUserId, graph.Nodes.Count, graph.ComparisonCount, clusters.Count, snapshot.State.RequestedRevision);
        await DispatchMetadataAsync();
    }

    private async Task RetryOwnerUpdateIfPendingAsync(Guid ownerUserId)
    {
        var state = await _clustering.GetStateAsync(ownerUserId);
        if (state == null || state.RequestedRevision <= state.CompletedRevision)
        {
            _logger.LogInformation("Cluster update already running for owner {OwnerUserId}; no newer revision pending.", ownerUserId);
            return;
        }

        var retryId = _jobs.Create(Job.FromExpression<IInsightClusteringService>(service => service.RebuildOwnerClustersAsync(ownerUserId)),
            new ScheduledState(LockBusyRetryDelay));
        await _clustering.SetPendingJobAsync(ownerUserId, retryId, _clock.GetUtcNow().UtcDateTime);
        _logger.LogInformation("Cluster update for owner {OwnerUserId} is locked; revision {Revision} rescheduled as job {JobId}.",
            ownerUserId, state.RequestedRevision, retryId);
    }

    public async Task<string> RequestOwnerUpdateAsync(Guid ownerUserId, bool forceFull = false)
    {
        await _clustering.RequestUpdateAsync(ownerUserId, _clock.GetUtcNow().UtcDateTime, forceFull);
        return await QueueOwnerAsync(ownerUserId);
    }

    public async Task DispatchPendingUpdatesAsync()
    {
        foreach (var owner in await _clustering.GetDueOwnersAsync(_clock.GetUtcNow().UtcDateTime, _options.DispatchBatchSize))
        {
            try { await QueueOwnerAsync(owner); }
            catch (Exception exception) { _logger.LogWarning(exception, "Unable to dispatch cluster update for owner {OwnerUserId}; durable revision retained.", owner); }
        }
        await DispatchMetadataAsync();
    }

    private async Task<string> QueueOwnerAsync(Guid owner)
    {
        await using var ownerLock = await _clustering.TryAcquireOwnerLockAsync(owner);
        var state = await _clustering.GetStateAsync(owner);
        if (state?.PendingJobId != null && (ownerLock == null || IsActiveJob(state.PendingJobId, state.JobQueuedAt)))
            return state.PendingJobId;
        var jobId = _jobs.Create(Job.FromExpression<IInsightClusteringService>(service => service.RebuildOwnerClustersAsync(owner)),
            new EnqueuedState(HangfireQueues.Clustering));
        await _clustering.SetPendingJobAsync(owner, jobId, _clock.GetUtcNow().UtcDateTime);
        return jobId;
    }

    private bool IsActiveJob(string? jobId, DateTime? queuedAt)
    {
        if (jobId == null || !queuedAt.HasValue
            || queuedAt.Value.AddSeconds(_options.JobRecoverySeconds) <= _clock.GetUtcNow().UtcDateTime)
            return false;
        using var connection = _storage.GetConnection();
        return connection.GetStateData(jobId)?.Name is "Enqueued" or "Scheduled" or "Processing";
    }

    // Retained nightly entry point now reconciles inputs, rather than regenerating names by age.
    public async Task RebuildStaleOwnerClustersAsync()
    {
        Guid? cursor = null;
        while (true)
        {
            var owners = await _clustering.GetOwnersPageAsync(cursor, _options.DispatchBatchSize);
            if (owners.Count == 0)
                break;
            foreach (var owner in owners)
            {
                await using var ownerLock = await _clustering.TryAcquireOwnerLockAsync(owner);
                if (ownerLock == null)
                    continue;
                var state = await _clustering.GetStateAsync(owner);
                if (state == null)
                {
                    await _clustering.RequestUpdateAsync(owner,
                        _clock.GetUtcNow().UtcDateTime.AddSeconds(_options.BatchWindowSeconds), false);
                    continue;
                }
                if (state.RequestedRevision > state.CompletedRevision)
                    continue;
                var snapshot = await _clustering.GetSnapshotAsync(owner);
                if (snapshot == null)
                    continue;
                var fingerprints = snapshot.Nodes.ToDictionary(node => node.ProcessedInsightId, node => node.Fingerprint);
                if (state.AlgorithmVersion != IncrementalTopicGraph.AlgorithmVersion
                    || snapshot.Records.Count != fingerprints.Count
                    || snapshot.Records.Any(record => !fingerprints.TryGetValue(record.Id, out var fingerprint)
                        || fingerprint != IncrementalTopicGraph.Fingerprint(record)))
                    await _clustering.RequestUpdateAsync(owner,
                        _clock.GetUtcNow().UtcDateTime.AddSeconds(_options.BatchWindowSeconds), false);
            }
            cursor = owners[^1];
        }
        await DispatchPendingUpdatesAsync();
    }

    private async Task DispatchMetadataAsync()
    {
        foreach (var cluster in await _clustering.GetPendingMetadataAsync(_options.DispatchBatchSize))
        {
            if (cluster.MetadataInputHash == null)
                continue;
            await using var metadataLock = await _clustering.TryAcquireMetadataLockAsync(cluster.Id);
            if (metadataLock == null || IsActiveJob(cluster.MetadataJobId, cluster.MetadataJobQueuedAt))
                continue;
            try
            {
                if (cluster.MetadataJobId != null)
                {
                    using var connection = _storage.GetConnection();
                    if (connection.GetStateData(cluster.MetadataJobId)?.Name == "Failed")
                    {
                        await _clustering.CompleteMetadataFallbackAsync(cluster.Id, cluster.MetadataInputHash);
                        _monitoring.RecordClusterMetadata("fallback");
                        continue;
                    }
                }
                var hash = cluster.MetadataInputHash;
                var id = _jobs.Create(Job.FromExpression<IInsightClusteringService>(service => service.GenerateClusterMetadataAsync(cluster.Id, hash)),
                    new EnqueuedState(HangfireQueues.Clustering));
                await _clustering.SetMetadataJobAsync(cluster.Id, hash, id, _clock.GetUtcNow().UtcDateTime);
            }
            catch (Exception exception) { _logger.LogWarning(exception, "Unable to dispatch topic naming for {ClusterId}; pending metadata retained.", cluster.Id); }
        }
    }

    private List<InsightCluster> BuildDesiredClusters(ClusteringSnapshot snapshot, ClusteringGraphResult graph, DateTime now)
    {
        var matches = TopicIdentityMatcher.Match(graph.Components.Select(component => component.Select(record => record.Id).ToHashSet()).ToList(), snapshot.Clusters);
        var result = new List<InsightCluster>();
        for (var index = 0; index < graph.Components.Count; index++)
        {
            var ranked = RankMembersByCentroid(graph.Components[index].ToHashSet());
            var summaries = ranked.Take(SummarySampleSize).Select(member => member.Record.Summary)
                .Where(summary => !string.IsNullOrWhiteSpace(summary)).ToList();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            { promptVersion = 1, model = _configuration["OpenAI:Model"] ?? "gpt-4", summaries }))));
            var old = matches.GetValueOrDefault(index);
            var id = old?.Id ?? Guid.NewGuid();
            var exact = old != null && old.Memberships.Select(member => member.ProcessedInsightId).ToHashSet()
                .SetEquals(ranked.Select(member => member.Record.Id));
            var sameRanking = exact && ranked.Select((member, rank) => old!.Memberships.Any(existing =>
                existing.ProcessedInsightId == member.Record.Id && existing.Rank == rank + 1
                && existing.SimilarityToCentroid == member.SimilarityToCentroid)).All(value => value);
            var bootstrapMetadata = old != null && old.MetadataInputHash == null && exact;
            var keywords = ExtractFallbackKeywords(summaries);
            var fallbackTitle = keywords.Count > 0 ? string.Join(" / ", keywords.Take(2)) : ranked[0].Record.Title;
            var appliedHash = bootstrapMetadata ? hash : old?.MetadataAppliedHash;
            var cluster = new InsightCluster
            {
                Id = id, OwnerUserId = snapshot.State.OwnerUserId,
                Title = old?.Title ?? TrimToLength(fallbackTitle, 60), Description = old?.Description,
                KeywordsJson = old?.KeywordsJson ?? JsonSerializer.Serialize(keywords.Take(3)),
                MemberCount = ranked.Count, RepresentativeProcessedInsightId = ranked[0].Record.Id,
                CreatedAt = old?.CreatedAt ?? now, UpdatedAt = sameRanking ? old!.UpdatedAt : now,
                LastComputedAt = sameRanking ? old!.LastComputedAt : now,
                MetadataInputHash = hash, MetadataAppliedHash = appliedHash,
                MetadataSummariesJson = JsonSerializer.Serialize(summaries), MetadataPending = appliedHash != hash,
                MetadataJobId = old?.MetadataInputHash == hash ? old.MetadataJobId : null,
                MetadataJobQueuedAt = old?.MetadataInputHash == hash ? old.MetadataJobQueuedAt : null
            };
            cluster.Memberships = ranked.Select((member, rank) => new InsightClusterMembership
            {
                InsightClusterId = id, ProcessedInsightId = member.Record.Id, Rank = rank + 1,
                SimilarityToCentroid = member.SimilarityToCentroid,
                CreatedAt = old?.Memberships.FirstOrDefault(item => item.ProcessedInsightId == member.Record.Id)?.CreatedAt ?? now
            }).ToList();
            result.Add(cluster);
            if (appliedHash == hash)
                _monitoring.RecordClusterMetadata("reused");
        }
        return result;
    }

    public async Task<IReadOnlyList<TopicClusterSummaryDto>> GetClusterSummariesAsync(Guid ownerUserId, int take = 5)
    {
        var clusters = await _unitOfWork.InsightClusters.GetTopAsync(ownerUserId, take);
        return clusters.Select(MapSummary).ToList();
    }

    public async Task<TopicClusterListPageDto> GetClusterListPageAsync(Guid ownerUserId, TopicClusterListQueryDto query)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        var normalizedQuery = string.IsNullOrWhiteSpace(query.Query) ? null : query.Query.Trim();
        var sortField = NormalizeSortField(query.SortField);
        var sortDirection = NormalizeSortDirection(query.SortDirection);
        var result = await _unitOfWork.InsightClusters.GetPagedAsync(ownerUserId, new TopicClusterQueryOptions
        {
            Page = page,
            PageSize = pageSize,
            Query = normalizedQuery,
            SortField = sortField,
            SortDirection = sortDirection
        });

        return new TopicClusterListPageDto
        {
            Items = result.Items.Select(MapSummary).ToList(),
            TotalCount = result.TotalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    private static string NormalizeSortField(string? sortField)
    {
        return sortField?.Trim() switch
        {
            "memberCount" => "memberCount",
            "updatedAt" => "updatedAt",
            "title" => "title",
            _ => DefaultSortField
        };
    }

    private static string NormalizeSortDirection(string? sortDirection)
    {
        return sortDirection?.Trim().ToLowerInvariant() switch
        {
            "asc" => "asc",
            "desc" => "desc",
            _ => DefaultSortDirection
        };
    }

    public async Task<TopicClusterDetailDto?> GetClusterDetailAsync(
        Guid ownerUserId,
        Guid clusterId,
        TopicClusterDetailQueryDto query)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        if (pageSize <= 0)
        {
            pageSize = DefaultDetailPageSize;
        }

        var sortField = NormalizeDetailSortField(query.SortField);
        var sortDirection = NormalizeDetailSortDirection(query.SortDirection);

        var cluster = await _unitOfWork.InsightClusters.GetDetailPagedAsync(ownerUserId, clusterId, new TopicClusterDetailQueryOptions
        {
            Page = page,
            PageSize = pageSize,
            SortField = sortField,
            SortDirection = sortDirection
        });

        return cluster == null ? null : MapDetail(cluster);
    }

    public async Task GenerateClusterMetadataAsync(Guid clusterId, string expectedHash)
    {
        await using var metadataLock = await _clustering.TryAcquireMetadataLockAsync(clusterId);
        var candidate = await _clustering.GetMetadataCandidateAsync(clusterId);
        if (metadataLock == null)
        {
            if (candidate is { MetadataPending: true } && candidate.MetadataInputHash == expectedHash)
            {
                var retryId = _jobs.Create(Job.FromExpression<IInsightClusteringService>(
                    service => service.GenerateClusterMetadataAsync(clusterId, expectedHash)), new ScheduledState(LockBusyRetryDelay));
                await _clustering.SetMetadataJobAsync(clusterId, expectedHash, retryId, _clock.GetUtcNow().UtcDateTime);
            }
            return;
        }
        if (candidate == null || !candidate.MetadataPending || candidate.MetadataInputHash != expectedHash)
        {
            _monitoring.RecordClusterMetadata("stale_skipped");
            return;
        }
        try
        {
            var summaries = JsonSerializer.Deserialize<List<string>>(candidate.MetadataSummariesJson) ?? [];
            var generated = await _contentProcessor.GenerateClusterMetadataAsync(summaries);
            var keywords = generated.Keywords.Select(keyword => keyword.Trim()).Where(keyword => keyword.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
            if (string.IsNullOrWhiteSpace(generated.Title) || keywords.Count == 0)
                throw new InvalidOperationException("Topic metadata must contain a title and keywords.");
            var applied = await _clustering.ApplyMetadataAsync(clusterId, expectedHash, TrimToLength(generated.Title.Trim(), 60),
                string.IsNullOrWhiteSpace(generated.Description) ? null : TrimToLength(generated.Description.Trim(), 160),
                JsonSerializer.Serialize(keywords), _clock.GetUtcNow().UtcDateTime);
            _monitoring.RecordClusterMetadata(applied ? "generated" : "stale_skipped");
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException)
        {
            await _clustering.CompleteMetadataFallbackAsync(clusterId, expectedHash);
            _monitoring.RecordClusterMetadata("fallback");
            _logger.LogWarning(exception, "Topic naming for {ClusterId} failed validation; published keyword name retained.", clusterId);
        }
    }

    private static List<RankedClusterMember> RankMembersByCentroid(HashSet<ProcessedInsightEmbeddingRecord> component)
    {
        var records = component.ToList();
        var dimensions = records[0].Embedding.Length;
        var centroid = new double[dimensions];

        foreach (var record in records)
        {
            for (var index = 0; index < dimensions; index++)
            {
                centroid[index] += record.Embedding[index];
            }
        }

        var magnitude = Math.Sqrt(centroid.Sum(value => value * value));
        if (magnitude > 0)
        {
            for (var index = 0; index < dimensions; index++)
            {
                centroid[index] /= magnitude;
            }
        }

        return records
            .Select(record => new RankedClusterMember(record, CosineSimilarity(record.Embedding, centroid)))
            .OrderByDescending(member => member.SimilarityToCentroid)
            .ThenBy(member => member.Record.Id)
            .ToList();
    }

    private static double CosineSimilarity(IReadOnlyList<float> left, IReadOnlyList<float> right)
    {
        double dot = 0;
        double leftNorm = 0;
        double rightNorm = 0;

        for (var index = 0; index < left.Count; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }

        if (leftNorm == 0 || rightNorm == 0)
        {
            return 0;
        }

        return dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }

    private static double CosineSimilarity(IReadOnlyList<float> left, IReadOnlyList<double> right)
    {
        double dot = 0;
        double leftNorm = 0;
        double rightNorm = 0;

        for (var index = 0; index < left.Count; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }

        if (leftNorm == 0 || rightNorm == 0)
        {
            return 0;
        }

        return dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }

    private static List<string> ExtractFallbackKeywords(IEnumerable<string> summaries)
    {
        return summaries
            .SelectMany(summary => summary
                .Split([' ', '\r', '\n', '\t', ',', '.', ';', ':', '!', '?', '(', ')', '[', ']', '"', '\''], StringSplitOptions.RemoveEmptyEntries)
                .Select(token => token.Trim().ToLowerInvariant()))
            .Where(token => token.Length >= 4 && !StopWords.Contains(token))
            .GroupBy(token => token)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key)
            .Select(group => group.Key)
            .Take(3)
            .ToList();
    }

    private static string TrimToLength(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength].TrimEnd();
    }

    private static TopicClusterSummaryDto MapSummary(InsightCluster cluster)
    {
        return new TopicClusterSummaryDto
        {
            Id = cluster.Id,
            Title = cluster.Title,
            Description = cluster.Description,
            Keywords = ReadKeywords(cluster.KeywordsJson),
            MemberCount = cluster.MemberCount,
            UpdatedAt = cluster.UpdatedAt,
            SuggestedLabel = BuildSuggestedLabel(cluster.Title),
            RepresentativeInsights = cluster.Memberships
                .OrderBy(membership => membership.Rank)
                .Take(3)
                .Select(membership => new TopicClusterRepresentativeInsightDto
                {
                    CaptureId = membership.ProcessedInsight.RawCaptureId,
                    ProcessedInsightId = membership.ProcessedInsightId,
                    Title = membership.ProcessedInsight.Title,
                    Summary = membership.ProcessedInsight.Summary,
                    SourceUrl = membership.ProcessedInsight.RawCapture.SourceUrl
                })
                .ToList()
        };
    }

    private static string NormalizeDetailSortField(string? sortField)
    {
        if (!TopicClusterMemberSortFields.IsValid(sortField))
        {
            return DefaultDetailSortField;
        }

        var normalized = sortField!.Trim();
        return normalized switch
        {
            _ when string.Equals(normalized, TopicClusterMemberSortFields.Rank, StringComparison.OrdinalIgnoreCase) =>
                TopicClusterMemberSortFields.Rank,
            _ when string.Equals(normalized, TopicClusterMemberSortFields.Similarity, StringComparison.OrdinalIgnoreCase) =>
                TopicClusterMemberSortFields.Similarity,
            _ when string.Equals(normalized, TopicClusterMemberSortFields.Title, StringComparison.OrdinalIgnoreCase) =>
                TopicClusterMemberSortFields.Title,
            _ => TopicClusterMemberSortFields.SourceUrl
        };
    }

    private static string NormalizeDetailSortDirection(string? sortDirection)
    {
        if (!SortDirections.IsValid(sortDirection))
        {
            return DefaultDetailSortDirection;
        }

        return sortDirection!.Trim().ToLowerInvariant();
    }

    private static TopicClusterDetailDto MapDetail(TopicClusterDetailQueryResult cluster)
    {
        return new TopicClusterDetailDto
        {
            Id = cluster.Id,
            Title = cluster.Title,
            Description = cluster.Description,
            Keywords = ReadKeywords(cluster.KeywordsJson),
            MemberCount = cluster.MemberCount,
            UpdatedAt = cluster.UpdatedAt,
            SuggestedLabel = BuildSuggestedLabel(cluster.Title),
            MembersPage = cluster.MembersPage,
            MembersPageSize = cluster.MembersPageSize,
            MembersTotalCount = cluster.MembersTotalCount,
            MembersSortField = cluster.MembersSortField,
            MembersSortDirection = cluster.MembersSortDirection,
            Members = cluster.Members
                .Select(member => new TopicClusterMembershipDto
                {
                    CaptureId = member.CaptureId,
                    ProcessedInsightId = member.ProcessedInsightId,
                    Title = member.Title,
                    Summary = member.Summary,
                    SourceUrl = member.SourceUrl,
                    Rank = member.Rank,
                    SimilarityToCentroid = member.SimilarityToCentroid,
                    Tags = member.Tags,
                    Labels = member.Labels
                        .Select(label => new LabelAssignmentDto
                        {
                            Category = label.Category,
                            Value = label.Value
                        })
                        .ToList()
                })
                .ToList()
        };
    }

    private static LabelAssignmentDto BuildSuggestedLabel(string title)
    {
        return new LabelAssignmentDto
        {
            Category = "Topic",
            Value = title
        };
    }

    private static List<string> ReadKeywords(string keywordsJson)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(keywordsJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed record RankedClusterMember(ProcessedInsightEmbeddingRecord Record, double SimilarityToCentroid);
}

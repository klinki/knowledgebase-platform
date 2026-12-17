using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Infrastructure.Data;
using SentinelKnowledgebase.Infrastructure.Repositories;

namespace SentinelKnowledgebase.Infrastructure.Clustering;

public class ClusteringRepository(ApplicationDbContext db, IOptions<ClusteringOptions> options) : IClusteringRepository
{
    public Task<IAsyncDisposable?> TryAcquireOwnerLockAsync(Guid ownerUserId) => AcquireLockAsync("owner", ownerUserId);
    public Task<IAsyncDisposable?> TryAcquireMetadataLockAsync(Guid clusterId) => AcquireLockAsync("metadata", clusterId);

    private async Task<IAsyncDisposable?> AcquireLockAsync(string kind, Guid id)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var ownsConnection = connection.State != ConnectionState.Open;
        if (ownsConnection)
            await db.Database.OpenConnectionAsync();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"sentinel:clustering:{kind}:{id}"));
        var key = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(hash);
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
        command.Parameters.AddWithValue("key", key);
        if (await command.ExecuteScalarAsync() is not true)
        {
            if (ownsConnection)
                await db.Database.CloseConnectionAsync();
            return null;
        }
        return new AdvisoryLock(db, connection, key, ownsConnection);
    }

    public Task<OwnerClusteringState?> GetStateAsync(Guid ownerUserId) => db.OwnerClusteringStates.AsNoTracking()
        .SingleOrDefaultAsync(item => item.OwnerUserId == ownerUserId);

    public async Task RequestUpdateAsync(Guid ownerUserId, DateTime now, bool forceFull)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "OwnerClusteringStates" ("OwnerUserId", "RequestedRevision", "CompletedRevision", "ForceFullRebuildRevision", "AlgorithmVersion", "NextUpdateAt")
            SELECT "Id", 1, 0, CASE WHEN {forceFull} THEN 1 ELSE 0 END, 0, {now} FROM "AspNetUsers" WHERE "Id" = {ownerUserId}
            ON CONFLICT ("OwnerUserId") DO UPDATE SET
              "RequestedRevision" = "OwnerClusteringStates"."RequestedRevision" + 1,
              "NextUpdateAt" = {now},
              "ForceFullRebuildRevision" = CASE WHEN {forceFull} THEN "OwnerClusteringStates"."RequestedRevision" + 1 ELSE "OwnerClusteringStates"."ForceFullRebuildRevision" END
            """);
    }

    public Task SetPendingJobAsync(Guid ownerUserId, string? jobId, DateTime now) => db.OwnerClusteringStates
        .Where(item => item.OwnerUserId == ownerUserId).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.PendingJobId, jobId).SetProperty(item => item.JobQueuedAt, jobId == null ? (DateTime?)null : now));

    public async Task<IReadOnlyList<Guid>> GetDueOwnersAsync(DateTime now, int take) => await db.OwnerClusteringStates.AsNoTracking()
        .Where(item => item.RequestedRevision > item.CompletedRevision && item.NextUpdateAt <= now
            && (item.PendingJobId == null || item.JobQueuedAt == null
                || item.JobQueuedAt <= now.AddSeconds(-options.Value.JobRecoverySeconds)))
        .OrderBy(item => item.NextUpdateAt).ThenBy(item => item.OwnerUserId)
        .Select(item => item.OwnerUserId).Take(take).ToListAsync();

    public async Task<IReadOnlyList<Guid>> GetOwnersPageAsync(Guid? afterOwnerId, int take)
    {
        var owners = db.ProcessedInsights.Select(item => item.OwnerUserId)
            .Union(db.OwnerClusteringStates.Select(item => item.OwnerUserId))
            .Union(db.InsightClusters.Select(item => item.OwnerUserId));
        if (afterOwnerId.HasValue)
            owners = owners.Where(id => id.CompareTo(afterOwnerId.Value) > 0);
        return await owners.OrderBy(id => id).Take(take).ToListAsync();
    }

    public async Task<ClusteringSnapshot?> GetSnapshotAsync(Guid ownerUserId)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var state = await GetStateAsync(ownerUserId);
        if (state == null)
        {
            await transaction.CommitAsync();
            return null;
        }
        var records = await new ProcessedInsightRepository(db).GetEmbeddingRecordsAsync(ownerUserId);
        var nodes = await db.ClusteringInputNodes.AsNoTracking().Where(item => item.OwnerUserId == ownerUserId).ToListAsync();
        var neighbors = await db.ClusteringNeighbors.AsNoTracking().Where(item => item.OwnerUserId == ownerUserId)
            .OrderBy(item => item.SourceInsightId).ThenBy(item => item.Rank).ToListAsync();
        var clusters = await db.InsightClusters.AsNoTracking().Where(item => item.OwnerUserId == ownerUserId)
            .Include(item => item.Memberships).ToListAsync();
        await transaction.CommitAsync();
        return new ClusteringSnapshot(state, records, nodes, neighbors, clusters);
    }

    public async Task CommitSnapshotAsync(ClusteringSnapshot snapshot, IReadOnlyList<ClusteringInputNode> nodes,
        IReadOnlyList<ClusteringNeighbor> neighbors, IReadOnlyList<InsightCluster> clusters, int algorithmVersion, DateTime now)
    {
        var owner = snapshot.State.OwnerUserId;
        // Raw SQL revision/naming updates can outlive a previous commit in the same scope.
        // Read fresh graph state under the locks instead of reusing tracked snapshots.
        foreach (var entry in db.ChangeTracker.Entries().Where(entry => entry.Entity is OwnerClusteringState
            or InsightCluster or InsightClusterMembership or ClusteringInputNode or ClusteringNeighbor).ToList())
            entry.State = EntityState.Detached;
        await using var transaction = await db.Database.BeginTransactionAsync();
        var state = await db.OwnerClusteringStates.FromSqlInterpolated($"""
            SELECT * FROM "OwnerClusteringStates" WHERE "OwnerUserId" = {owner} FOR UPDATE
            """).SingleAsync();
        var existingClusters = await db.InsightClusters.FromSqlInterpolated($"""
            SELECT * FROM "InsightClusters" WHERE "OwnerUserId" = {owner} FOR UPDATE
            """).ToDictionaryAsync(item => item.Id);

        var oldEdges = snapshot.Neighbors.GroupBy(item => item.SourceInsightId).ToDictionary(group => group.Key,
            group => group.OrderBy(item => item.Rank).Select(item => (item.TargetInsightId, item.Similarity)).ToList());
        var newEdges = neighbors.GroupBy(item => item.SourceInsightId).ToDictionary(group => group.Key,
            group => group.OrderBy(item => item.Rank).Select(item => (item.TargetInsightId, item.Similarity)).ToList());
        var changedSources = oldEdges.Keys.Union(newEdges.Keys).Where(id =>
            !oldEdges.GetValueOrDefault(id, []).SequenceEqual(newEdges.GetValueOrDefault(id, []))).ToList();
        if (changedSources.Count > 0)
            await db.ClusteringNeighbors.Where(item => item.OwnerUserId == owner && changedSources.Contains(item.SourceInsightId)).ExecuteDeleteAsync();

        var active = nodes.Select(item => item.ProcessedInsightId).ToHashSet();
        var storedNodes = await db.ClusteringInputNodes.Where(item => item.OwnerUserId == owner).ToDictionaryAsync(item => item.ProcessedInsightId);
        db.ClusteringInputNodes.RemoveRange(storedNodes.Values.Where(item => !active.Contains(item.ProcessedInsightId)));
        foreach (var node in nodes)
        {
            if (storedNodes.TryGetValue(node.ProcessedInsightId, out var stored))
                stored.Fingerprint = node.Fingerprint;
            else
                db.ClusteringInputNodes.Add(node);
        }
        await db.SaveChangesAsync();
        var changedSourceSet = changedSources.ToHashSet();
        db.ClusteringNeighbors.AddRange(neighbors.Where(item => changedSourceSet.Contains(item.SourceInsightId)));

        var desiredMemberships = clusters.SelectMany(item => item.Memberships).ToDictionary(item => item.ProcessedInsightId);
        var oldMemberships = await db.InsightClusterMemberships.AsNoTracking()
            .Where(item => item.InsightCluster.OwnerUserId == owner).ToDictionaryAsync(item => item.ProcessedInsightId);
        var changedMembers = oldMemberships.Keys.Union(desiredMemberships.Keys).Where(id =>
            !oldMemberships.TryGetValue(id, out var old) || !desiredMemberships.TryGetValue(id, out var next)
            || old.InsightClusterId != next.InsightClusterId || old.Rank != next.Rank
            || old.SimilarityToCentroid != next.SimilarityToCentroid).ToList();
        if (changedMembers.Count > 0)
            await db.InsightClusterMemberships.Where(item => changedMembers.Contains(item.ProcessedInsightId)
                && item.InsightCluster.OwnerUserId == owner).ExecuteDeleteAsync();

        var desiredIds = clusters.Select(item => item.Id).ToHashSet();
        db.InsightClusters.RemoveRange(existingClusters.Values.Where(item => !desiredIds.Contains(item.Id)));
        foreach (var desired in clusters)
        {
            desired.Memberships = [];
            if (existingClusters.TryGetValue(desired.Id, out var existing))
            {
                // A naming job may have completed since the graph snapshot was read.
                desired.Title = existing.Title;
                desired.Description = existing.Description;
                desired.KeywordsJson = existing.KeywordsJson;
                if (existing.MetadataInputHash == desired.MetadataInputHash)
                {
                    desired.MetadataAppliedHash = existing.MetadataAppliedHash;
                    desired.MetadataPending = existing.MetadataPending;
                    desired.MetadataJobId = existing.MetadataJobId;
                    desired.MetadataJobQueuedAt = existing.MetadataJobQueuedAt;
                }
                db.Entry(existing).CurrentValues.SetValues(desired);
            }
            else
                db.InsightClusters.Add(desired);
        }
        await db.SaveChangesAsync();
        var changedMemberSet = changedMembers.ToHashSet();
        db.InsightClusterMemberships.AddRange(desiredMemberships.Values.Where(item => changedMemberSet.Contains(item.ProcessedInsightId)));

        state.CompletedRevision = Math.Max(state.CompletedRevision, snapshot.State.RequestedRevision);
        state.AlgorithmVersion = algorithmVersion;
        if (state.ForceFullRebuildRevision <= state.CompletedRevision)
            state.ForceFullRebuildRevision = 0;
        state.NextUpdateAt = state.RequestedRevision > state.CompletedRevision
            ? now.AddSeconds(options.Value.BatchWindowSeconds) : null;
        state.PendingJobId = null;
        state.JobQueuedAt = null;
        state.LastReconciledAt = now;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task<IReadOnlyList<InsightCluster>> GetPendingMetadataAsync(int take) => await db.InsightClusters.AsNoTracking()
        .Where(item => item.MetadataPending).OrderBy(item => item.MetadataJobQueuedAt).ThenBy(item => item.Id).Take(take).ToListAsync();
    public Task<InsightCluster?> GetMetadataCandidateAsync(Guid clusterId) => db.InsightClusters.AsNoTracking()
        .SingleOrDefaultAsync(item => item.Id == clusterId);
    public Task SetMetadataJobAsync(Guid clusterId, string expectedHash, string? jobId, DateTime now) => db.InsightClusters
        .Where(item => item.Id == clusterId && item.MetadataInputHash == expectedHash && item.MetadataPending)
        .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.MetadataJobId, jobId)
            .SetProperty(item => item.MetadataJobQueuedAt, jobId == null ? (DateTime?)null : now));

    public async Task<bool> ApplyMetadataAsync(Guid clusterId, string expectedHash, string title, string? description,
        string keywordsJson, DateTime now) => await db.InsightClusters
        .Where(item => item.Id == clusterId && item.MetadataPending && item.MetadataInputHash == expectedHash)
        .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Title, title)
            .SetProperty(item => item.Description, description).SetProperty(item => item.KeywordsJson, keywordsJson)
            .SetProperty(item => item.MetadataAppliedHash, expectedHash).SetProperty(item => item.MetadataPending, false)
            .SetProperty(item => item.MetadataJobId, (string?)null).SetProperty(item => item.MetadataJobQueuedAt, (DateTime?)null)
            .SetProperty(item => item.UpdatedAt, now)) > 0;

    public Task CompleteMetadataFallbackAsync(Guid clusterId, string expectedHash) => db.InsightClusters
        .Where(item => item.Id == clusterId && item.MetadataInputHash == expectedHash)
        .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.MetadataAppliedHash, expectedHash)
            .SetProperty(item => item.MetadataPending, false).SetProperty(item => item.MetadataJobId, (string?)null)
            .SetProperty(item => item.MetadataJobQueuedAt, (DateTime?)null));

    private sealed class AdvisoryLock(ApplicationDbContext context, NpgsqlConnection connection, long key, bool ownsConnection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (connection.State == ConnectionState.Open)
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", connection);
                command.Parameters.AddWithValue("key", key);
                await command.ExecuteScalarAsync();
            }
            if (ownsConnection)
                await context.Database.CloseConnectionAsync();
        }
    }
}

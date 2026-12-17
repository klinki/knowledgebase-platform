using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pgvector;
using SentinelKnowledgebase.Application.Services.Interfaces;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Domain.Enums;
using SentinelKnowledgebase.Infrastructure.Clustering;
using SentinelKnowledgebase.Infrastructure.Data;
using Xunit;

namespace SentinelKnowledgebase.IntegrationTests;

[Collection("IntegrationTests")]
public class ClusteringWorkflowTests(IntegrationTestFixture fixture)
{
    [Fact]
    public async Task Rebuild_UnchangedInputs_PreservesTopicIdentityTimestampsAndMetadata()
    {
        var owner = await CreateOwnerAsync();
        await SeedAsync(owner, 6);
        FakeContentProcessor.ResetObservations();
        var first = await RebuildAsync(owner);
        first.MetadataPending.Should().BeTrue();
        FakeContentProcessor.MetadataCalls.Should().Be(0, "group publication must not wait for AI naming");
        using (var scope = fixture.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IInsightClusteringService>()
                .GenerateClusterMetadataAsync(first.Id, first.MetadataInputHash!);

        var named = await TopicAsync(owner);
        named.MetadataPending.Should().BeFalse();
        FakeContentProcessor.MetadataCalls.Should().Be(1);
        var unchanged = await RebuildAsync(owner);

        unchanged.Id.Should().Be(first.Id);
        unchanged.Title.Should().Be(named.Title);
        unchanged.UpdatedAt.Should().Be(named.UpdatedAt);
        unchanged.LastComputedAt.Should().Be(named.LastComputedAt);
        unchanged.MetadataPending.Should().BeFalse();
        FakeContentProcessor.MetadataCalls.Should().Be(1);
    }

    [Fact]
    public async Task Rebuild_EarlyEmptyRun_CompletedDeferredInputsRemainDueWithoutTopicRows()
    {
        var owner = await CreateOwnerAsync();
        using (var scope = fixture.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IClusteringRepository>();
            await repository.RequestUpdateAsync(owner, DateTime.UtcNow, false);
            await scope.ServiceProvider.GetRequiredService<IInsightClusteringService>().RebuildOwnerClustersAsync(owner);
        }
        await SeedAsync(owner, 6);
        using (var scope = fixture.CreateScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IClusteringRepository>();
            var state = await repository.GetStateAsync(owner);
            state!.RequestedRevision.Should().BeGreaterThan(state.CompletedRevision);
            (await repository.GetDueOwnersAsync(DateTime.UtcNow.AddHours(1), 1000)).Should().Contain(owner);
        }
        (await RebuildAsync(owner)).MemberCount.Should().Be(6);
    }

    [Fact]
    public async Task AdvisoryLock_DifferentScopes_CannotUpdateAnOwnerConcurrently()
    {
        var owner = await CreateOwnerAsync();
        using var first = fixture.CreateScope();
        using var second = fixture.CreateScope();
        await using (var lease = await first.ServiceProvider.GetRequiredService<IClusteringRepository>().TryAcquireOwnerLockAsync(owner))
        {
            lease.Should().NotBeNull();
            (await second.ServiceProvider.GetRequiredService<IClusteringRepository>().TryAcquireOwnerLockAsync(owner)).Should().BeNull();
        }
        await using var recovered = await second.ServiceProvider.GetRequiredService<IClusteringRepository>().TryAcquireOwnerLockAsync(owner);
        recovered.Should().NotBeNull();
    }

    [Fact]
    public async Task Commit_MutationAfterSnapshot_DoesNotAcknowledgeTheNewerRevision()
    {
        var owner = await CreateOwnerAsync();
        await SeedAsync(owner, 1);
        using var scope = fixture.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IClusteringRepository>();
        await using var lease = await repository.TryAcquireOwnerLockAsync(owner);
        var snapshot = await repository.GetSnapshotAsync(owner);
        await SeedAsync(owner, 1, startIndex: 2);
        await repository.CommitSnapshotAsync(snapshot!, [], [], [], 1, DateTime.UtcNow);
        var state = await repository.GetStateAsync(owner);

        state!.CompletedRevision.Should().Be(snapshot!.State.RequestedRevision);
        state.RequestedRevision.Should().BeGreaterThan(state.CompletedRevision);
        state.NextUpdateAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Metadata_ObsoleteHash_IsDiscardedWithoutAnAiCall()
    {
        var owner = await CreateOwnerAsync();
        await SeedAsync(owner, 6);
        var topic = await RebuildAsync(owner);
        FakeContentProcessor.ResetObservations();
        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IInsightClusteringService>().GenerateClusterMetadataAsync(topic.Id, "obsolete");

        FakeContentProcessor.MetadataCalls.Should().Be(0);
        (await TopicAsync(owner)).MetadataPending.Should().BeTrue();
    }

    private async Task<Guid> CreateOwnerAsync()
    {
        var member = await fixture.CreateMemberClientAsync();
        using var client = member.Client;
        return await fixture.GetUserIdByEmailAsync(member.Email);
    }

    [Fact]
    public async Task Rebuild_DeletedInput_RepairsPersistedNeighborsAndTopicMemberships()
    {
        var owner = await CreateOwnerAsync();
        await SeedAsync(owner, 7);
        var original = await RebuildAsync(owner);
        Guid deletedInsight;
        using (var scope = fixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            deletedInsight = (await db.InsightClusterMemberships.AsNoTracking()
                .Where(item => item.InsightClusterId == original.Id).FirstAsync()).ProcessedInsightId;
            var capture = await db.ProcessedInsights.AsNoTracking().SingleAsync(item => item.Id == deletedInsight);
            await new SentinelKnowledgebase.Infrastructure.Repositories.RawCaptureRepository(db).DeleteAsync(capture.RawCaptureId, owner);
        }
        var repaired = await RebuildAsync(owner);
        repaired.Id.Should().Be(original.Id);
        repaired.MemberCount.Should().Be(6);
        using var verify = fixture.CreateScope();
        var actual = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await actual.ClusteringInputNodes.AnyAsync(item => item.ProcessedInsightId == deletedInsight)).Should().BeFalse();
        (await actual.ClusteringNeighbors.AnyAsync(item => item.SourceInsightId == deletedInsight || item.TargetInsightId == deletedInsight)).Should().BeFalse();
    }

    [Fact]
    public async Task ApplyMetadata_HashChangedSinceRead_RejectsTheLateResponse()
    {
        var owner = await CreateOwnerAsync();
        await SeedAsync(owner, 6);
        var topic = await RebuildAsync(owner);
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.InsightClusters.Where(item => item.Id == topic.Id).ExecuteUpdateAsync(setters =>
            setters.SetProperty(item => item.MetadataInputHash, "new-generation"));
        var applied = await scope.ServiceProvider.GetRequiredService<IClusteringRepository>()
            .ApplyMetadataAsync(topic.Id, topic.MetadataInputHash!, "Obsolete name", null, "[]", DateTime.UtcNow);

        applied.Should().BeFalse();
        (await TopicAsync(owner)).Title.Should().Be(topic.Title);
    }

    private async Task SeedAsync(Guid owner, int count, int startIndex = 1)
    {
        await fixture.ExecuteDbContextAsync(db =>
        {
            foreach (var index in Enumerable.Range(startIndex, count))
            {
                var captureId = Guid.NewGuid();
                var insightId = Guid.NewGuid();
                db.RawCaptures.Add(new RawCapture
                {
                    Id = captureId, OwnerUserId = owner, SourceUrl = "", ContentType = ContentType.Note,
                    RawContent = $"GPU serving {index}", Status = CaptureStatus.Completed,
                    Metadata = "{\"deferClustering\":true}",
                    ProcessedInsight = new ProcessedInsight
                    {
                        Id = insightId, OwnerUserId = owner, RawCaptureId = captureId,
                        Title = $"GPU serving {index}", Summary = $"GPU infrastructure serving {index}",
                        EmbeddingVector = new EmbeddingVector
                        {
                            Id = Guid.NewGuid(), ProcessedInsightId = insightId,
                            Vector = new Vector(Enumerable.Range(0, 1536).Select(i => i == 0 ? 1f : 0f).ToArray())
                        }
                    }
                });
            }
            return Task.CompletedTask;
        });
    }

    private async Task<InsightCluster> RebuildAsync(Guid owner)
    {
        using var scope = fixture.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IInsightClusteringService>().RebuildOwnerClustersAsync(owner);
        return await TopicAsync(owner);
    }

    [Fact]
    public async Task Bootstrap_LegacyTopic_ReusesItsIdentityAndGeneratedName()
    {
        var owner = await CreateOwnerAsync();
        await SeedAsync(owner, 6);
        var legacyId = Guid.NewGuid();
        await fixture.ExecuteDbContextAsync(async db =>
        {
            var ids = await db.ProcessedInsights.Where(item => item.OwnerUserId == owner).Select(item => item.Id).ToListAsync();
            ids.Sort();
            db.InsightClusters.Add(new InsightCluster
            {
                Id = legacyId, OwnerUserId = owner, Title = "Preserved legacy name", KeywordsJson = "[\"gpu\"]", MemberCount = 6,
                Memberships = ids.Select((id, rank) => new InsightClusterMembership
                {
                    ProcessedInsightId = id, InsightClusterId = legacyId, Rank = rank + 1, SimilarityToCentroid = 1
                }).ToList()
            });
        });
        FakeContentProcessor.ResetObservations();

        var bootstrapped = await RebuildAsync(owner);

        bootstrapped.Id.Should().Be(legacyId);
        bootstrapped.Title.Should().Be("Preserved legacy name");
        bootstrapped.MetadataPending.Should().BeFalse();
        bootstrapped.MetadataAppliedHash.Should().Be(bootstrapped.MetadataInputHash);
        FakeContentProcessor.MetadataCalls.Should().Be(0);
    }

    private async Task<InsightCluster> TopicAsync(Guid owner)
    {
        using var scope = fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().InsightClusters.AsNoTracking()
            .SingleAsync(item => item.OwnerUserId == owner);
    }
}

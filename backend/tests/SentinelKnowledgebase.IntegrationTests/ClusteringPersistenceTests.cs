using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pgvector;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Domain.Enums;
using SentinelKnowledgebase.Infrastructure.Data;
using SentinelKnowledgebase.Infrastructure.Repositories;
using Xunit;

namespace SentinelKnowledgebase.IntegrationTests;

[Collection("IntegrationTests")]
public class ClusteringPersistenceTests(IntegrationTestFixture fixture)
{
    [Fact]
    public async Task SaveChanges_InsightCompletion_CommitsOwnerRevisionWithTheInsight()
    {
        var member = await fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var owner = await fixture.GetUserIdByEmailAsync(member.Email);
        var capture = CreateInsight(owner);

        await fixture.ExecuteDbContextAsync(db =>
        {
            db.RawCaptures.Add(capture);
            return Task.CompletedTask;
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var state = await db.OwnerClusteringStates.SingleAsync(item => item.OwnerUserId == owner);
        state.RequestedRevision.Should().Be(1);
        state.CompletedRevision.Should().Be(0);
        state.NextUpdateAt.Should().NotBeNull();
        (await db.InsightClusters.CountAsync(item => item.OwnerUserId == owner)).Should().Be(0);
    }

    [Fact]
    public async Task SaveChanges_RolledBackTransaction_DoesNotLeaveARevisionOrInsight()
    {
        var member = await fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var owner = await fixture.GetUserIdByEmailAsync(member.Email);
        using (var scope = fixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.RawCaptures.Add(CreateInsight(owner));
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        using var verify = fixture.CreateScope();
        var actual = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await actual.OwnerClusteringStates.AnyAsync(item => item.OwnerUserId == owner)).Should().BeFalse();
        (await actual.ProcessedInsights.AnyAsync(item => item.OwnerUserId == owner)).Should().BeFalse();
    }

    [Fact]
    public async Task DeleteAndBulkDelete_ProcessedInputs_AdvanceOwnerRevision()
    {
        var member = await fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var owner = await fixture.GetUserIdByEmailAsync(member.Email);
        var first = CreateInsight(owner);
        var second = CreateInsight(owner);
        await fixture.ExecuteDbContextAsync(db =>
        {
            db.RawCaptures.AddRange(first, second);
            return Task.CompletedTask;
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var repository = new RawCaptureRepository(db);
        await repository.DeleteAsync(first.Id, owner);
        await repository.DeleteByIdsAsync(owner, [second.Id]);

        var state = await db.OwnerClusteringStates.AsNoTracking().SingleAsync(item => item.OwnerUserId == owner);
        state.RequestedRevision.Should().Be(3);
        (await db.ProcessedInsights.CountAsync(item => item.OwnerUserId == owner)).Should().Be(0);
    }

    private static RawCapture CreateInsight(Guid owner)
    {
        var captureId = Guid.NewGuid();
        var insightId = Guid.NewGuid();
        return new RawCapture
        {
            Id = captureId, OwnerUserId = owner, SourceUrl = "", ContentType = ContentType.Note,
            RawContent = "GPU infrastructure", Status = CaptureStatus.Completed,
            ProcessedInsight = new ProcessedInsight
            {
                Id = insightId, OwnerUserId = owner, RawCaptureId = captureId, Title = "GPU",
                Summary = "GPU infrastructure", EmbeddingVector = new EmbeddingVector
                {
                    Id = Guid.NewGuid(), ProcessedInsightId = insightId,
                    Vector = new Vector(Enumerable.Range(0, 1536).Select(index => index == 0 ? 1f : 0f).ToArray())
                }
            }
        };
    }

    [Fact]
    public async Task SaveChanges_ContinuousArrivals_DoNotPostponeTheFirstBatchWindow()
    {
        var member = await fixture.CreateMemberClientAsync();
        using var client = member.Client;
        var owner = await fixture.GetUserIdByEmailAsync(member.Email);
        DateTime? firstDue;
        await fixture.ExecuteDbContextAsync(db => { db.RawCaptures.Add(CreateInsight(owner)); return Task.CompletedTask; });
        using (var scope = fixture.CreateScope())
            firstDue = (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().OwnerClusteringStates
                .AsNoTracking().SingleAsync(item => item.OwnerUserId == owner)).NextUpdateAt;
        await fixture.ExecuteDbContextAsync(db => { db.RawCaptures.Add(CreateInsight(owner)); return Task.CompletedTask; });
        using var verify = fixture.CreateScope();
        var state = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().OwnerClusteringStates
            .AsNoTracking().SingleAsync(item => item.OwnerUserId == owner);
        state.RequestedRevision.Should().Be(2);
        state.NextUpdateAt.Should().Be(firstDue);
    }
}

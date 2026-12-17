using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SentinelKnowledgebase.Infrastructure.Data;
using Testcontainers.PostgreSql;
using Xunit;

namespace SentinelKnowledgebase.IntegrationTests;

public class ClusteringMigrationTests
{
    [Fact]
    public async Task Migration_PopulatedLegacyDatabase_PreservesTopicsAndSeedsOwnerRecovery()
    {
        await using var container = new PostgreSqlBuilder("pgvector/pgvector:pg18")
            .WithDatabase("clustering_upgrade").WithUsername("postgres").WithPassword("upgrade-test").Build();
        await container.StartAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(container.GetConnectionString(), builder =>
        {
            builder.UseVector();
            builder.MigrationsAssembly("SentinelKnowledgebase.Migrations");
        }).Options;
        await using var db = new ApplicationDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20260811043201_TelegramBindingIntegrity");
        var owner = Guid.NewGuid();
        var topic = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AspNetUsers" ("Id", "DisplayName", "EmailConfirmed", "PhoneNumberConfirmed", "TwoFactorEnabled", "LockoutEnabled", "AccessFailedCount")
            VALUES ({owner}, 'Upgrade Owner', false, false, false, false, 0)
            """);
        var insights = new List<Guid>();
        for (var index = 0; index < 6; index++)
        {
            var capture = Guid.NewGuid();
            var insight = Guid.NewGuid();
            insights.Add(insight);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "RawCaptures" ("Id", "OwnerUserId", "SourceUrl", "ContentType", "RawContent", "Status", "CreatedAt", "IsDeleted")
                VALUES ({capture}, {owner}, '', 3, 'GPU infrastructure', 2, {now}, false)
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "ProcessedInsights" ("Id", "OwnerUserId", "RawCaptureId", "Title", "Summary", "ProcessedAt", "IsDeleted")
                VALUES ({insight}, {owner}, {capture}, 'GPU', 'GPU infrastructure', {now}, false)
                """);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "InsightClusters" ("Id", "OwnerUserId", "Title", "KeywordsJson", "MemberCount", "LastComputedAt", "CreatedAt", "UpdatedAt")
            VALUES ({topic}, {owner}, 'Existing topic name', '["gpu"]', 6, {now}, {now}, {now})
            """);
        for (var rank = 0; rank < insights.Count; rank++)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "InsightClusterMemberships" ("ProcessedInsightId", "InsightClusterId", "Rank", "SimilarityToCentroid", "CreatedAt")
                VALUES ({insights[rank]}, {topic}, {rank + 1}, 1, {now})
                """);

        await migrator.MigrateAsync();

        var applied = await db.Database.GetAppliedMigrationsAsync();
        applied.Should().Equal(db.Database.GetMigrations());
        applied.Should().Contain("20261010170330_IncrementalTopicClustering");
        db.Database.HasPendingModelChanges().Should().BeFalse();
        var existing = await db.InsightClusters.AsNoTracking().Include(item => item.Memberships).SingleAsync();
        existing.Id.Should().Be(topic);
        existing.Title.Should().Be("Existing topic name");
        existing.Memberships.Should().HaveCount(6);
        var state = await db.OwnerClusteringStates.AsNoTracking().SingleAsync();
        state.OwnerUserId.Should().Be(owner);
        state.RequestedRevision.Should().BeGreaterThan(state.CompletedRevision);
        state.NextUpdateAt.Should().NotBeNull();
    }
}

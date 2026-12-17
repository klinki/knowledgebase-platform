using AwesomeAssertions;
using SentinelKnowledgebase.Application.Services.Clustering;
using SentinelKnowledgebase.Domain.Entities;
using Xunit;

namespace SentinelKnowledgebase.UnitTests;

public class TopicIdentityMatcherTests
{
    [Fact]
    public void Match_UnchangedAndGrowingTopics_PreservesExistingIdentity()
    {
        var ids = Enumerable.Range(1, 8).Select(index => new Guid(index, 0, 0, new byte[8])).ToArray();
        var topic = Topic(ids.Take(3));

        TopicIdentityMatcher.Match([ids.Take(3).ToHashSet()], [topic])[0].Id.Should().Be(topic.Id);
        TopicIdentityMatcher.Match([ids.ToHashSet()], [topic])[0].Id.Should().Be(topic.Id);
    }

    [Fact]
    public void Match_MergeAndSplit_RetainsLargestContributorAndDescendant()
    {
        var ids = Enumerable.Range(1, 9).Select(index => new Guid(index, 0, 0, new byte[8])).ToArray();
        var large = Topic(ids.Take(6));
        var small = Topic(ids.Skip(6));
        TopicIdentityMatcher.Match([ids.ToHashSet()], [small, large])[0].Id.Should().Be(large.Id);
        var parent = Topic(ids);
        var split = TopicIdentityMatcher.Match([ids.Take(6).ToHashSet(), ids.Skip(6).ToHashSet()], [parent]);
        split.Should().ContainKey(0).And.NotContainKey(1);
        split[0].Id.Should().Be(parent.Id);
    }

    private static InsightCluster Topic(IEnumerable<Guid> ids) => new()
    {
        Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow,
        Memberships = ids.Select(id => new InsightClusterMembership { ProcessedInsightId = id }).ToList()
    };
}

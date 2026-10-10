using System.Diagnostics;
using AwesomeAssertions;
using SentinelKnowledgebase.Application.Services.Clustering;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Infrastructure.Repositories;
using Xunit;
using Xunit.Abstractions;

namespace SentinelKnowledgebase.UnitTests;

public class IncrementalTopicGraphTests(ITestOutputHelper output)
{
    [Fact]
    public void Update_UnchangedInputs_PerformsNoComparisonsAndPreservesNeighbors()
    {
        var records = CreateRecords(12, 8);
        var initial = IncrementalTopicGraph.Update(records, [], [], forceFull: true);

        var unchanged = IncrementalTopicGraph.Update(records, initial.Nodes, initial.Neighbors);

        unchanged.ComparisonCount.Should().Be(0);
        CanonicalNeighbors(unchanged.Neighbors).Should().Equal(CanonicalNeighbors(initial.Neighbors));
    }

    [Fact]
    public void Update_AdditionsDeletionsAndEmbeddingChanges_MatchesIndependentFullOracle()
    {
        var records = CreateRecords(24, 4).ToList();
        var graph = IncrementalTopicGraph.Update(records, [], []);
        var random = new Random(827);

        for (var iteration = 0; iteration < 80; iteration++)
        {
            if (iteration % 3 == 0)
                records.Add(CreateRecord(100 + iteration, RandomVector(random, 4)));
            else if (iteration % 3 == 1)
                records.RemoveAt(random.Next(records.Count));
            else
            {
                var index = random.Next(records.Count);
                records[index].Embedding = RandomVector(random, 4);
            }

            graph = IncrementalTopicGraph.Update(records, graph.Nodes, graph.Neighbors);

            CanonicalNeighbors(graph.Neighbors).Should().Equal(CanonicalNeighbors(OracleNeighbors(records)),
                $"mutation {iteration} must preserve exact nearest-neighbor semantics");
        }
    }

    [Fact]
    public void Update_ThresholdMinimumSizeAndOutliers_PreservesGroupingRules()
    {
        var records = new List<ProcessedInsightEmbeddingRecord>
        {
            CreateRecord(1, [1, 0, 0]), CreateRecord(2, [1, 0, 0]), CreateRecord(3, [1, 0, 0]),
            CreateRecord(4, [0, 1, 0]), CreateRecord(5, [0, 1, 0]), CreateRecord(6, [0, 1, 0]),
            CreateRecord(7, [-1, 0, 0])
        };
        var graph = IncrementalTopicGraph.Update(records, [], []);

        graph.Components.Select(component => component.Count).Should().Equal(3, 3);
        graph.Components.SelectMany(component => component).Should().NotContain(record => record.Id == records[6].Id);
        IncrementalTopicGraph.Update(records.Take(5).ToList(), [], []).Components.Should().BeEmpty();
        IncrementalTopicGraph.CosineSimilarity([0, 0], [1, 0]).Should().Be(0);
        IncrementalTopicGraph.CosineSimilarity([0.72f, 0.693974f], [1, 0]).Should().BeApproximately(0.72, 0.00001);
    }

    [Fact]
    public void Update_SingleInsertionIntoTenThousandIndexedInputs_OnlyComparesNewPairs()
    {
        var records = CreateRecords(10000, 1536).ToList();
        // Independent random unit vectors in 1536 dimensions are far below 0.72.
        // The fixture represents an already indexed graph of isolated nodes.
        var nodes = records.Select(record => new ClusteringInputNode
        {
            OwnerUserId = record.OwnerUserId, ProcessedInsightId = record.Id,
            Fingerprint = IncrementalTopicGraph.Fingerprint(record)
        }).ToList();
        records.Add(CreateRecord(20000, RandomVector(new Random(719), 1536)));
        var watch = Stopwatch.StartNew();

        var graph = IncrementalTopicGraph.Update(records, nodes, []);

        graph.ComparisonCount.Should().Be(10000);
        graph.UsedFullBuild.Should().BeFalse();
        output.WriteLine($"10,000-item insertion: {graph.ComparisonCount:N0} comparisons in {watch.ElapsedMilliseconds} ms.");
    }

    private static IReadOnlyList<ProcessedInsightEmbeddingRecord> CreateRecords(int count, int dimensions)
    {
        var random = new Random(9301);
        return Enumerable.Range(1, count).Select(index => CreateRecord(index, RandomVector(random, dimensions))).ToList();
    }

    [Fact]
    public void Update_BootstrapAndHubDeletion_ReportsSeparateComparisonCosts()
    {
        var records = Enumerable.Range(1, 200).Select(index => CreateRecord(index, Enumerable.Repeat(1f, 64).ToArray())).ToList();
        var watch = Stopwatch.StartNew();
        var initial = IncrementalTopicGraph.Update(records, [], []);
        initial.ComparisonCount.Should().Be(200L * 199 / 2);
        output.WriteLine($"200-item bootstrap: {initial.ComparisonCount:N0} comparisons in {watch.ElapsedMilliseconds} ms.");
        records.RemoveAt(0);
        watch.Restart();
        var deleted = IncrementalTopicGraph.Update(records, initial.Nodes, initial.Neighbors);
        CanonicalNeighbors(deleted.Neighbors).Should().Equal(CanonicalNeighbors(OracleNeighbors(records)));
        output.WriteLine($"Hub deletion: {deleted.ComparisonCount:N0} comparisons in {watch.ElapsedMilliseconds} ms.");
    }

    private static ProcessedInsightEmbeddingRecord CreateRecord(int index, float[] embedding) => new()
    {
        Id = new Guid(index, 0, 0, new byte[8]), OwnerUserId = new Guid("00000001-0000-0000-0000-000000000001"),
        Title = $"Input {index}", Summary = $"Summary {index}", SourceUrl = "", Embedding = embedding
    };

    private static float[] RandomVector(Random random, int dimensions)
    {
        var vector = Enumerable.Range(0, dimensions).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray();
        var magnitude = Math.Sqrt(vector.Sum(value => (double)value * value));
        return vector.Select(value => (float)(value / magnitude)).ToArray();
    }

    private static List<ClusteringNeighbor> OracleNeighbors(IReadOnlyList<ProcessedInsightEmbeddingRecord> records) =>
        records.SelectMany(source => records.Where(target => target.Id != source.Id)
            .Select(target => new { Target = target, Similarity = OracleCosine(source.Embedding, target.Embedding) })
            .Where(item => item.Similarity >= 0.72)
            .OrderByDescending(item => item.Similarity).ThenBy(item => item.Target.Id).Take(5)
            .Select((item, rank) => new ClusteringNeighbor
            {
                OwnerUserId = source.OwnerUserId, SourceInsightId = source.Id, TargetInsightId = item.Target.Id,
                Similarity = item.Similarity, Rank = rank + 1
            })).ToList();

    private static double OracleCosine(float[] left, float[] right)
    {
        double dot = 0, leftNorm = 0, rightNorm = 0;
        for (var index = 0; index < left.Length; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }
        return leftNorm == 0 || rightNorm == 0 ? 0 : dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
    }

    private static IEnumerable<string> CanonicalNeighbors(IEnumerable<ClusteringNeighbor> neighbors) => neighbors
        .OrderBy(item => item.SourceInsightId).ThenBy(item => item.Rank)
        .Select(item => $"{item.SourceInsightId}:{item.Rank}:{item.TargetInsightId}");
}

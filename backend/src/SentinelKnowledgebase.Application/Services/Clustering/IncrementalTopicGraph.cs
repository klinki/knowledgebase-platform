using System.Security.Cryptography;
using System.Text;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Infrastructure.Repositories;

namespace SentinelKnowledgebase.Application.Services.Clustering;

public static class IncrementalTopicGraph
{
    public const int AlgorithmVersion = 1;
    public const int MinimumInsightCount = 6;
    public const int MinimumClusterSize = 3;
    public const int NeighborLimit = 5;
    public const double SimilarityThreshold = 0.72;

    public static ClusteringGraphResult Update(
        IReadOnlyList<ProcessedInsightEmbeddingRecord> records,
        IReadOnlyList<ClusteringInputNode> previousNodes,
        IReadOnlyList<ClusteringNeighbor> previousNeighbors,
        bool forceFull = false)
    {
        var ordered = records.OrderBy(record => record.Id).ToList();
        if (ordered.Select(record => record.OwnerUserId).Distinct().Skip(1).Any())
            throw new ArgumentException("A graph update must contain inputs from exactly one owner.", nameof(records));
        if (ordered.Select(record => record.Embedding.Length).Distinct().Skip(1).Any())
            throw new ArgumentException("All graph inputs must use the same embedding dimensions.", nameof(records));

        var lookup = ordered.ToDictionary(record => record.Id);
        var previous = previousNodes.ToDictionary(node => node.ProcessedInsightId);
        var nodes = ordered.Select(record => new ClusteringInputNode
        {
            OwnerUserId = record.OwnerUserId, ProcessedInsightId = record.Id, Fingerprint = Fingerprint(record)
        }).ToList();
        var fullBuild = forceFull || (previous.Count == 0 && ordered.Count > 0);
        var changed = nodes.Where(node => fullBuild || !previous.TryGetValue(node.ProcessedInsightId, out var old)
                || old.Fingerprint != node.Fingerprint)
            .Select(node => node.ProcessedInsightId).ToHashSet();
        var neighbors = ordered.ToDictionary(record => record.Id, _ => new List<(Guid Id, double Similarity)>());
        var refill = new HashSet<Guid>();

        if (!fullBuild)
        {
            foreach (var edge in previousNeighbors)
            {
                if (!lookup.ContainsKey(edge.SourceInsightId) || changed.Contains(edge.SourceInsightId))
                    continue;
                if (!lookup.ContainsKey(edge.TargetInsightId) || changed.Contains(edge.TargetInsightId))
                    refill.Add(edge.SourceInsightId);
                else
                    AddNeighbor(neighbors[edge.SourceInsightId], edge.TargetInsightId, edge.Similarity);
            }
        }

        // Losing an old top-five candidate requires finding its exact replacement.
        foreach (var source in refill)
            neighbors[source].Clear();

        var norms = ordered.ToDictionary(record => record.Id, record => Magnitude(record.Embedding));
        long comparisons = 0;
        void Compare(ProcessedInsightEmbeddingRecord source, ProcessedInsightEmbeddingRecord target)
        {
            comparisons++;
            var similarity = Cosine(source.Embedding, target.Embedding, norms[source.Id], norms[target.Id]);
            AddNeighbor(neighbors[source.Id], target.Id, similarity);
            AddNeighbor(neighbors[target.Id], source.Id, similarity);
        }

        foreach (var source in ordered.Where(record => changed.Contains(record.Id)))
        {
            foreach (var target in ordered)
            {
                if (source.Id == target.Id || (changed.Contains(target.Id) && source.Id.CompareTo(target.Id) > 0))
                    continue;
                Compare(source, target);
            }
        }

        foreach (var source in ordered.Where(record => refill.Contains(record.Id)))
        {
            foreach (var target in ordered)
            {
                if (source.Id == target.Id || changed.Contains(target.Id)
                    || (refill.Contains(target.Id) && source.Id.CompareTo(target.Id) > 0))
                    continue;
                Compare(source, target);
            }
        }

        var edges = ordered.SelectMany(source => neighbors[source.Id].Select((neighbor, rank) => new ClusteringNeighbor
        {
            OwnerUserId = source.OwnerUserId, SourceInsightId = source.Id, TargetInsightId = neighbor.Id,
            Similarity = neighbor.Similarity, Rank = rank + 1
        })).ToList();
        var components = ordered.Count < MinimumInsightCount ? [] : BuildComponents(ordered, neighbors);
        return new ClusteringGraphResult(nodes, edges, components, comparisons, fullBuild);
    }

    public static string Fingerprint(ProcessedInsightEmbeddingRecord record)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(record.Title);
            writer.Write(record.Summary);
            writer.Write(record.Embedding.Length);
            foreach (var value in record.Embedding)
                writer.Write(value);
        }
        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
    }

    public static double CosineSimilarity(IReadOnlyList<float> left, IReadOnlyList<float> right) =>
        Cosine(left, right, Magnitude(left), Magnitude(right));

    private static double Magnitude(IReadOnlyList<float> vector)
    {
        double squared = 0;
        foreach (var value in vector)
            squared += value * value;
        return Math.Sqrt(squared);
    }

    private static double Cosine(IReadOnlyList<float> left, IReadOnlyList<float> right, double leftNorm, double rightNorm)
    {
        if (leftNorm == 0 || rightNorm == 0)
            return 0;
        double dot = 0;
        for (var index = 0; index < left.Count; index++)
            dot += left[index] * right[index];
        return dot / (leftNorm * rightNorm);
    }

    private static void AddNeighbor(List<(Guid Id, double Similarity)> neighbors, Guid targetId, double similarity)
    {
        if (!double.IsFinite(similarity) || similarity < SimilarityThreshold)
            return;
        var existing = neighbors.FindIndex(item => item.Id == targetId);
        if (existing >= 0)
            neighbors.RemoveAt(existing);
        var position = neighbors.FindIndex(item => similarity > item.Similarity
            || (similarity == item.Similarity && targetId.CompareTo(item.Id) < 0));
        if (position < 0)
            position = neighbors.Count;
        if (position < NeighborLimit)
        {
            neighbors.Insert(position, (targetId, similarity));
            if (neighbors.Count > NeighborLimit)
                neighbors.RemoveAt(NeighborLimit);
        }
    }

    private static IReadOnlyList<IReadOnlyList<ProcessedInsightEmbeddingRecord>> BuildComponents(
        IReadOnlyList<ProcessedInsightEmbeddingRecord> records,
        IReadOnlyDictionary<Guid, List<(Guid Id, double Similarity)>> neighbors)
    {
        var lookup = records.ToDictionary(record => record.Id);
        var targets = neighbors.ToDictionary(pair => pair.Key, pair => pair.Value.Select(item => item.Id).ToHashSet());
        var visited = new HashSet<Guid>();
        var components = new List<IReadOnlyList<ProcessedInsightEmbeddingRecord>>();
        foreach (var record in records)
        {
            if (!visited.Add(record.Id))
                continue;
            var component = new List<ProcessedInsightEmbeddingRecord>();
            var pending = new Stack<Guid>();
            pending.Push(record.Id);
            while (pending.TryPop(out var id))
            {
                component.Add(lookup[id]);
                foreach (var target in targets[id])
                {
                    if (targets[target].Contains(id) && visited.Add(target))
                        pending.Push(target);
                }
            }
            if (component.Count >= MinimumClusterSize)
                components.Add(component.OrderBy(item => item.Id).ToList());
        }
        return components;
    }
}

public sealed record ClusteringGraphResult(
    IReadOnlyList<ClusteringInputNode> Nodes,
    IReadOnlyList<ClusteringNeighbor> Neighbors,
    IReadOnlyList<IReadOnlyList<ProcessedInsightEmbeddingRecord>> Components,
    long ComparisonCount,
    bool UsedFullBuild);

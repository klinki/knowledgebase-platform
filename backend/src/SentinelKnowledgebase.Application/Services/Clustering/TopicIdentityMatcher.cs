using SentinelKnowledgebase.Domain.Entities;

namespace SentinelKnowledgebase.Application.Services.Clustering;

public static class TopicIdentityMatcher
{
    public static Dictionary<int, InsightCluster> Match(IReadOnlyList<HashSet<Guid>> components, IReadOnlyList<InsightCluster> existing)
    {
        var matches = new Dictionary<int, InsightCluster>();
        var used = new HashSet<Guid>();
        var memberships = existing.ToDictionary(cluster => cluster.Id,
            cluster => cluster.Memberships.Select(member => member.ProcessedInsightId).ToHashSet());
        foreach (var index in Enumerable.Range(0, components.Count))
        {
            var exact = existing.Where(cluster => !used.Contains(cluster.Id) && memberships[cluster.Id].SetEquals(components[index]))
                .OrderBy(cluster => cluster.CreatedAt).ThenBy(cluster => cluster.Id).FirstOrDefault();
            if (exact != null)
            {
                matches[index] = exact;
                used.Add(exact.Id);
            }
        }
        var candidates = Enumerable.Range(0, components.Count).Where(index => !matches.ContainsKey(index))
            .SelectMany(index => existing.Where(cluster => !used.Contains(cluster.Id)).Select(cluster => new
            {
                Index = index, Cluster = cluster,
                Overlap = components[index].Count(id => memberships[cluster.Id].Contains(id)),
                MinimumSize = Math.Min(components[index].Count, memberships[cluster.Id].Count)
            }))
            .Where(item => item.MinimumSize > 0 && item.Overlap * 2 >= item.MinimumSize)
            .OrderByDescending(item => item.Overlap).ThenBy(item => item.Cluster.CreatedAt).ThenBy(item => item.Cluster.Id)
            .ThenBy(item => components[item.Index].Min()).ToList();
        foreach (var candidate in candidates)
        {
            if (!matches.ContainsKey(candidate.Index) && used.Add(candidate.Cluster.Id))
                matches[candidate.Index] = candidate.Cluster;
        }
        return matches;
    }
}

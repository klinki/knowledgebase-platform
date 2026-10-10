using Hangfire;
using SentinelKnowledgebase.Application.Hangfire;
using SentinelKnowledgebase.Application.Services.Interfaces;

namespace SentinelKnowledgebase.Worker;

public sealed class ClusteringScheduleHostedService(IRecurringJobManager recurringJobs, IServiceScopeFactory scopes) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        recurringJobs.AddOrUpdate<IInsightClusteringService>("dispatch-pending-insight-clusters", HangfireQueues.Clustering,
            service => service.DispatchPendingUpdatesAsync(), Cron.Minutely);
        recurringJobs.AddOrUpdate<IInsightClusteringService>("refresh-stale-insight-clusters", HangfireQueues.Clustering,
            service => service.RebuildStaleOwnerClustersAsync(), Cron.Daily);
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IInsightClusteringService>().RebuildStaleOwnerClustersAsync();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

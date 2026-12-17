using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using SentinelKnowledgebase.Application.Hangfire;
using SentinelKnowledgebase.Application.Services.Interfaces;

namespace SentinelKnowledgebase.Worker;

// Registers clustering schedules and queues a reconcile in the background, so a database outage or a large
// collection never blocks or fails worker startup. Hangfire retries the reconcile job itself if it fails.
public sealed class ClusteringScheduleHostedService(
    IRecurringJobManager recurringJobs,
    IBackgroundJobClient jobs,
    ILogger<ClusteringScheduleHostedService> logger) : BackgroundService
{
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = InitialRetryDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                ScheduleClustering();
                return;
            }
            catch (Exception exception)
            {
                if (stoppingToken.IsCancellationRequested)
                    return;
                logger.LogWarning(exception, "Unable to schedule clustering jobs; retrying in {Delay}.", delay);
            }

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }

    private void ScheduleClustering()
    {
        recurringJobs.AddOrUpdate<IInsightClusteringService>("dispatch-pending-insight-clusters", HangfireQueues.Clustering,
            service => service.DispatchPendingUpdatesAsync(), Cron.Minutely);
        recurringJobs.AddOrUpdate<IInsightClusteringService>("refresh-stale-insight-clusters", HangfireQueues.Clustering,
            service => service.RebuildStaleOwnerClustersAsync(), Cron.Daily);
        jobs.Create(Job.FromExpression<IInsightClusteringService>(service => service.RebuildStaleOwnerClustersAsync()),
            new EnqueuedState(HangfireQueues.Clustering));
    }
}

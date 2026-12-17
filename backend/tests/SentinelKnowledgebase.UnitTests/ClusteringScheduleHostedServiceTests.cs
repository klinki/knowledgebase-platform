using AwesomeAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SentinelKnowledgebase.Application.Hangfire;
using SentinelKnowledgebase.Application.Services.Interfaces;
using SentinelKnowledgebase.Worker;
using Xunit;

namespace SentinelKnowledgebase.UnitTests;

public class ClusteringScheduleHostedServiceTests
{
    private readonly IRecurringJobManagerV2 _recurringJobs = Substitute.For<IRecurringJobManagerV2>();
    private readonly IBackgroundJobClient _jobs = Substitute.For<IBackgroundJobClient>();

    private ClusteringScheduleHostedService CreateService() => new(_recurringJobs, _jobs,
        NullLogger<ClusteringScheduleHostedService>.Instance)
    {
        InitialRetryDelay = TimeSpan.FromMilliseconds(1),
        MaxRetryDelay = TimeSpan.FromMilliseconds(5)
    };

    [Fact]
    public async Task Start_QueuesReconcileAsClusteringJobInsteadOfRunningItInline()
    {
        var service = CreateService();

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        _recurringJobs.ReceivedWithAnyArgs(2).AddOrUpdate(default!, default!, default!, default!);
        _jobs.Received(1).Create(
            Arg.Is<Job>(job => job.Method.Name == nameof(IInsightClusteringService.RebuildStaleOwnerClustersAsync)),
            Arg.Is<IState>(state => state is EnqueuedState && ((EnqueuedState)state).Queue == HangfireQueues.Clustering));
    }

    [Fact]
    public async Task Start_StorageUnavailable_DoesNotFailStartupAndRetriesUntilScheduled()
    {
        var attempts = 0;
        _jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns(_ =>
        {
            if (++attempts < 3)
                throw new InvalidOperationException("database unavailable");
            return "reconcile";
        });
        var service = CreateService();

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));

        attempts.Should().Be(3);
    }

    [Fact]
    public async Task Stop_WhileRetryingUnavailableStorage_EndsWithoutError()
    {
        var failedAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns(_ =>
        {
            failedAttempt.TrySetResult();
            throw new InvalidOperationException("database unavailable");
        });
        var service = CreateService();

        await service.StartAsync(CancellationToken.None);
        await failedAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        service.ExecuteTask!.Status.Should().Be(TaskStatus.RanToCompletion, service.ExecuteTask.Exception?.ToString());
    }
}

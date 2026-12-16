using AwesomeAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SentinelKnowledgebase.Application.Services;
using SentinelKnowledgebase.Application.Services.Interfaces;
using SentinelKnowledgebase.Domain.Entities;
using SentinelKnowledgebase.Infrastructure.Clustering;
using SentinelKnowledgebase.Infrastructure.Repositories;
using Xunit;

namespace SentinelKnowledgebase.UnitTests;

public class ClusteringDispatchTests
{
    private readonly IClusteringRepository _repository = Substitute.For<IClusteringRepository>();
    private readonly IBackgroundJobClient _jobs = Substitute.For<IBackgroundJobClient>();
    private readonly IStorageConnection _connection = Substitute.For<IStorageConnection>();
    private readonly IContentProcessor _processor = Substitute.For<IContentProcessor>();
    private readonly InsightClusteringService _service;
    private readonly Guid _owner = Guid.NewGuid();

    public ClusteringDispatchTests()
    {
        var storage = Substitute.For<JobStorage>();
        storage.GetConnection().Returns(_connection);
        _repository.TryAcquireOwnerLockAsync(Arg.Any<Guid>()).Returns(new Lease());
        _repository.TryAcquireMetadataLockAsync(Arg.Any<Guid>()).Returns(new Lease());
        _repository.GetDueOwnersAsync(Arg.Any<DateTime>(), Arg.Any<int>()).Returns(new[] { _owner });
        _repository.GetPendingMetadataAsync(Arg.Any<int>()).Returns(Array.Empty<InsightCluster>());
        _repository.GetStateAsync(_owner).Returns(new OwnerClusteringState { OwnerUserId = _owner, RequestedRevision = 1 });
        _jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns("replacement");
        _service = new InsightClusteringService(Substitute.For<IUnitOfWork>(), _processor,
            Substitute.For<ILogger<InsightClusteringService>>(), _repository, _jobs, storage, TimeProvider.System,
            Options.Create(new ClusteringOptions()), new ConfigurationBuilder().Build(), Substitute.For<IMonitoringService>());
    }

    [Fact]
    public async Task Request_ExistingActiveJob_CoalescesRepeatedRequests()
    {
        _repository.GetStateAsync(_owner).Returns(new OwnerClusteringState
        {
            OwnerUserId = _owner, PendingJobId = "existing", JobQueuedAt = DateTime.UtcNow, RequestedRevision = 1
        });
        _connection.GetStateData("existing").Returns(new StateData { Name = "Enqueued" });

        (await _service.RequestOwnerUpdateAsync(_owner)).Should().Be("existing");
        (await _service.RequestOwnerUpdateAsync(_owner, true)).Should().Be("existing");

        _jobs.DidNotReceive().Create(Arg.Any<Job>(), Arg.Any<IState>());
        await _repository.Received(1).RequestUpdateAsync(_owner, Arg.Any<DateTime>(), true);
    }

    [Fact]
    public async Task Request_MissingJob_ReplacesTheLostDispatch()
    {
        _repository.GetStateAsync(_owner).Returns(new OwnerClusteringState
        {
            OwnerUserId = _owner, PendingJobId = "missing", JobQueuedAt = DateTime.UtcNow, RequestedRevision = 1
        });

        (await _service.RequestOwnerUpdateAsync(_owner)).Should().Be("replacement");

        await _repository.Received(1).SetPendingJobAsync(_owner, "replacement", Arg.Any<DateTime>());
    }

    [Fact]
    public async Task Dispatch_QueueWriteFails_LeavesTheRevisionAvailableForRetry()
    {
        _jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Throws(new InvalidOperationException("storage unavailable"));

        await _service.DispatchPendingUpdatesAsync();

        await _repository.DidNotReceive().SetPendingJobAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>());
        (await _repository.GetStateAsync(_owner))!.RequestedRevision.Should().Be(1);
    }

    [Fact]
    public async Task Dispatch_InterruptedProcessingLease_CanBeRequeuedAfterExpiry()
    {
        _repository.GetStateAsync(_owner).Returns(new OwnerClusteringState
        {
            OwnerUserId = _owner, PendingJobId = "interrupted", JobQueuedAt = DateTime.UtcNow.AddMinutes(-10), RequestedRevision = 1
        });
        _connection.GetStateData("interrupted").Returns(new StateData { Name = "Processing" });

        await _service.DispatchPendingUpdatesAsync();

        await _repository.Received(1).SetPendingJobAsync(_owner, "replacement", Arg.Any<DateTime>());
    }

    [Fact]
    public async Task Naming_ResponseBecomesStale_DoesNotReplaceCurrentMetadata()
    {
        var topic = new InsightCluster
        {
            Id = Guid.NewGuid(), MetadataInputHash = "snapshot", MetadataPending = true, MetadataSummariesJson = "[\"GPU\"]"
        };
        _repository.GetMetadataCandidateAsync(topic.Id).Returns(topic);
        _processor.GenerateClusterMetadataAsync(Arg.Any<IReadOnlyCollection<string>>()).Returns(new ClusterMetadata
        {
            Title = "GPU", Keywords = ["gpu"]
        });
        _repository.ApplyMetadataAsync(topic.Id, "snapshot", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>())
            .Returns(false);

        await _service.GenerateClusterMetadataAsync(topic.Id, "snapshot");

        await _repository.Received(1).ApplyMetadataAsync(topic.Id, "snapshot", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>());
        await _repository.DidNotReceive().CompleteMetadataFallbackAsync(topic.Id, "snapshot");
    }

    [Fact]
    public async Task Rebuild_LockBusyWithPendingRevision_ReschedulesInsteadOfDroppingTheWork()
    {
        _repository.TryAcquireOwnerLockAsync(_owner).Returns((IAsyncDisposable?)null);
        _repository.GetStateAsync(_owner).Returns(new OwnerClusteringState
        {
            OwnerUserId = _owner, RequestedRevision = 2, CompletedRevision = 1, PendingJobId = "current"
        });

        await _service.RebuildOwnerClustersAsync(_owner);

        _jobs.Received(1).Create(Arg.Is<Job>(job => job.Method.Name == nameof(IInsightClusteringService.RebuildOwnerClustersAsync)),
            Arg.Is<IState>(state => state is ScheduledState));
        await _repository.Received(1).SetPendingJobAsync(_owner, "replacement", Arg.Any<DateTime>());
        await _repository.DidNotReceive().GetSnapshotAsync(_owner);
    }

    [Fact]
    public async Task Rebuild_LockBusyWithNothingPending_DoesNotReschedule()
    {
        _repository.TryAcquireOwnerLockAsync(_owner).Returns((IAsyncDisposable?)null);
        _repository.GetStateAsync(_owner).Returns(new OwnerClusteringState
        {
            OwnerUserId = _owner, RequestedRevision = 2, CompletedRevision = 2
        });

        await _service.RebuildOwnerClustersAsync(_owner);

        _jobs.DidNotReceive().Create(Arg.Any<Job>(), Arg.Any<IState>());
        await _repository.DidNotReceive().SetPendingJobAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>());
    }

    [Theory]
    [InlineData(true, "snapshot", true)]
    [InlineData(false, "snapshot", false)]
    [InlineData(true, "newer", false)]
    public async Task Naming_LockBusy_ReschedulesOnlyWhileTheSameInputIsPending(bool pending, string currentHash, bool expectRetry)
    {
        var topic = new InsightCluster { Id = Guid.NewGuid(), MetadataInputHash = currentHash, MetadataPending = pending };
        _repository.TryAcquireMetadataLockAsync(topic.Id).Returns((IAsyncDisposable?)null);
        _repository.GetMetadataCandidateAsync(topic.Id).Returns(topic);

        await _service.GenerateClusterMetadataAsync(topic.Id, "snapshot");

        if (expectRetry)
        {
            _jobs.Received(1).Create(Arg.Is<Job>(job => job.Method.Name == nameof(IInsightClusteringService.GenerateClusterMetadataAsync)),
                Arg.Is<IState>(state => state is ScheduledState));
            await _repository.Received(1).SetMetadataJobAsync(topic.Id, "snapshot", "replacement", Arg.Any<DateTime>());
        }
        else
        {
            _jobs.DidNotReceive().Create(Arg.Any<Job>(), Arg.Any<IState>());
        }

        await _processor.DidNotReceive().GenerateClusterMetadataAsync(Arg.Any<IReadOnlyCollection<string>>());
    }

    private sealed class Lease : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

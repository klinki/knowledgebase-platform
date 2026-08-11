using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using NSubstitute;

using SentinelKnowledgebase.Application.Services.Interfaces;
using SentinelKnowledgebase.Application.Services.Telegram;
using SentinelKnowledgebase.Worker;

using Xunit;

namespace SentinelKnowledgebase.UnitTests;

public class TelegramPollingHostedServiceTests
{
    [Fact]
    public async Task HostedService_TransientPollingFailure_RetriesNextCycle()
    {
        var secondAttemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attemptCount = 0;
        var telegramIntegrationService = Substitute.For<ITelegramIntegrationService>();
        telegramIntegrationService
            .PollAndIngestAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => PollAsync(callInfo.Arg<CancellationToken>()));

        async Task PollAsync(CancellationToken cancellationToken)
        {
            attemptCount++;
            if (attemptCount == 1)
            {
                throw new HttpRequestException("Temporary Telegram failure.");
            }

            secondAttemptStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        var services = new ServiceCollection();
        services.AddScoped(_ => telegramIntegrationService);
        await using var provider = services.BuildServiceProvider();
        var hostedService = new TelegramPollingHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TelegramIntegrationOptions
            {
                BotToken = "test-token",
                PollCadenceSeconds = 0
            }),
            NullLogger<TelegramPollingHostedService>.Instance);

        await hostedService.StartAsync(CancellationToken.None);
        await secondAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await hostedService.StopAsync(CancellationToken.None);

        Assert.Equal(2, attemptCount);
    }

    [Fact]
    public async Task HostedService_MissingBotToken_DoesNotStartPolling()
    {
        var telegramIntegrationService = Substitute.For<ITelegramIntegrationService>();
        var services = new ServiceCollection();
        services.AddScoped(_ => telegramIntegrationService);
        await using var provider = services.BuildServiceProvider();
        var hostedService = new TelegramPollingHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TelegramIntegrationOptions { BotToken = string.Empty }),
            NullLogger<TelegramPollingHostedService>.Instance);

        await hostedService.StartAsync(CancellationToken.None);
        await hostedService.StopAsync(CancellationToken.None);

        await telegramIntegrationService.DidNotReceive().PollAndIngestAsync(Arg.Any<CancellationToken>());
    }
}

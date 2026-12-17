using Hangfire;
using Hangfire.PostgreSql;
using Serilog;
using SentinelKnowledgebase.Application;
using SentinelKnowledgebase.Application.Hangfire;
using SentinelKnowledgebase.Application.Services.Interfaces;
using SentinelKnowledgebase.Application.Services.Telegram;
using SentinelKnowledgebase.Infrastructure;
using SentinelKnowledgebase.Worker;

namespace SentinelKnowledgebase.Worker;

public static class WorkerServiceRegistration
{
    public static IServiceCollection AddSentinelWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddApplication();
        services.AddInfrastructure(configuration);
        services
            .AddOptions<TelegramIntegrationOptions>()
            .Bind(configuration.GetSection(TelegramIntegrationOptions.SectionName))
            .Validate(options => options.PollTimeoutSeconds is >= 0 and <= 50, "Telegram poll timeout must be between 0 and 50 seconds.")
            .Validate(options => options.PollLimit is >= 1 and <= 100, "Telegram poll limit must be between 1 and 100.")
            .Validate(options => options.PollCadenceSeconds is >= 1 and <= 3600, "Telegram poll cadence must be between 1 and 3600 seconds.")
            .Validate(options => options.LinkCodeTtlMinutes is >= 1 and <= 1440, "Telegram link-code TTL must be between 1 and 1440 minutes.")
            .Validate(options => options.MaxRawContentLength is >= 1 and <= 10000, "Telegram capture length must be between 1 and 10000 characters.")
            .ValidateOnStart();
        services.AddSingleton<CaptureProcessingStateFilter>();

        var hangfireRetryAttempts = configuration.GetValue<int?>("Hangfire:RetryAttempts") ?? 10;
        var hangfireRetryDelays = configuration.GetSection("Hangfire:RetryDelaysInSeconds").Get<int[]>();
        var configuredQueues = configuration.GetSection("Hangfire:Queues").Get<string[]>();
        var hangfireQueues = configuredQueues is { Length: > 0 }
            ? configuredQueues
            : [HangfireQueues.Default, HangfireQueues.Clustering];
        var retryFilter = new AutomaticRetryAttribute
        {
            Attempts = hangfireRetryAttempts
        };
        if (hangfireRetryDelays is { Length: > 0 })
        {
            retryFilter.DelaysInSeconds = hangfireRetryDelays;
        }
        services.AddHangfire((provider, hangfire) => hangfire
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UseFilter(retryFilter)
            .UseFilter(provider.GetRequiredService<CaptureProcessingStateFilter>())
            .UsePostgreSqlStorage(options =>
                options.UseNpgsqlConnection(configuration.GetConnectionString("DefaultConnection"))));
        services.AddHangfireServer(options => options.Queues = hangfireQueues);
        services.AddHostedService<TelegramPollingHostedService>();

        services.AddHostedService<ClusteringScheduleHostedService>();
        return services;
    }
}

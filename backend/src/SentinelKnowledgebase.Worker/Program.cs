using Hangfire;
using Hangfire.PostgreSql;
using Serilog;
using SentinelKnowledgebase.Application;
using SentinelKnowledgebase.Application.Hangfire;
using SentinelKnowledgebase.Application.Services.Interfaces;
using SentinelKnowledgebase.Application.Services.Telegram;
using SentinelKnowledgebase.Infrastructure;
using SentinelKnowledgebase.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilog((services, loggerConfiguration) =>
{
    loggerConfiguration
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext();
});

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services
    .AddOptions<TelegramIntegrationOptions>()
    .Bind(builder.Configuration.GetSection(TelegramIntegrationOptions.SectionName))
    .Validate(options => options.PollTimeoutSeconds is >= 0 and <= 50, "Telegram poll timeout must be between 0 and 50 seconds.")
    .Validate(options => options.PollLimit is >= 1 and <= 100, "Telegram poll limit must be between 1 and 100.")
    .Validate(options => options.PollCadenceSeconds is >= 1 and <= 3600, "Telegram poll cadence must be between 1 and 3600 seconds.")
    .Validate(options => options.LinkCodeTtlMinutes is >= 1 and <= 1440, "Telegram link-code TTL must be between 1 and 1440 minutes.")
    .Validate(options => options.MaxRawContentLength is >= 1 and <= 10000, "Telegram capture length must be between 1 and 10000 characters.")
    .ValidateOnStart();
builder.Services.AddSingleton<CaptureProcessingStateFilter>();

var hangfireRetryAttempts = builder.Configuration.GetValue<int?>("Hangfire:RetryAttempts") ?? 10;
var hangfireRetryDelays = builder.Configuration.GetSection("Hangfire:RetryDelaysInSeconds").Get<int[]>();
var configuredQueues = builder.Configuration.GetSection("Hangfire:Queues").Get<string[]>();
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
builder.Services.AddHangfire(configuration => configuration
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseFilter(retryFilter)
    .UsePostgreSqlStorage(options =>
        options.UseNpgsqlConnection(builder.Configuration.GetConnectionString("DefaultConnection"))));
builder.Services.AddHangfireServer(options => options.Queues = hangfireQueues);
builder.Services.AddHostedService<TelegramPollingHostedService>();

var host = builder.Build();
GlobalJobFilters.Filters.Add(host.Services.GetRequiredService<CaptureProcessingStateFilter>());

var recurringJobManager = host.Services.GetRequiredService<IRecurringJobManager>();
recurringJobManager.AddOrUpdate<IInsightClusteringService>(
    "refresh-stale-insight-clusters",
    HangfireQueues.Clustering,
    service => service.RebuildStaleOwnerClustersAsync(),
    Cron.Daily);
host.Run();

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

builder.Services.AddSentinelWorker(builder.Configuration);
var host = builder.Build();
host.Run();

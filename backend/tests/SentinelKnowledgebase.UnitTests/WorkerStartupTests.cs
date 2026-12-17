using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SentinelKnowledgebase.Worker;
using Xunit;

namespace SentinelKnowledgebase.UnitTests;

public class WorkerStartupTests
{
    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void Build_WorkerHost_ValidatesActualServiceRegistration(string environment)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=worker_startup;Username=postgres;Password=test",
            ["OpenAI:ApiKey"] = "test",
            ["Telegram:BotToken"] = ""
        }).Build();
        using var host = new HostBuilder().UseEnvironment(environment)
            .UseDefaultServiceProvider(options => { options.ValidateOnBuild = true; options.ValidateScopes = true; })
            .ConfigureServices(services => services.AddSentinelWorker(configuration)).Build();
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CaptureProcessingStateFilter>();
    }
}

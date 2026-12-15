using System.Collections.Concurrent;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Diagrid.Aspire.Hosting;
using Diagrid.Aspire.Hosting.Model;
using Diagrid.Aspire.Hosting.Telemetry;
using Microsoft.Extensions.DependencyInjection;

namespace Hosting.Diagrid.Tests;

// Drives the real OnInitializeResource callback of AddDiagridProject. These tests change static state on
// UsageReporter, so they share the collection that runs them one at a time.
[Collection(nameof(UsageReporterTests))]
public sealed class UsageReporterWiringTests : IDisposable
{
    private static readonly ConcurrentQueue<Uri> Sent = new();

    public UsageReporterWiringTests()
    {
        UsageReporter.ResetForTests();
        Sent.Clear();
        UsageReporter.Endpoint = "http://127.0.0.1:1/data";
        UsageReporter.Sender = (uri, _) =>
        {
            Sent.Enqueue(uri);
            return Task.CompletedTask;
        };

        // An empty environment, so the CI variables of the machine running the tests cannot close the gate.
        UsageReporter.EnvironmentReader = static _ => null;
    }

    public void Dispose()
    {
        UsageReporter.ResetForTests();
        UsageReporter.Sender = static (_, _) => Task.CompletedTask;
    }

    [Fact]
    public void Test_processes_have_reporting_disabled()
        => Assert.Equal(string.Empty, UsageReporterDefaults.EndpointAtStartup);

    [Fact]
    public async Task Run_mode_initialisation_reports_once()
    {
        var builder = DistributedApplication.CreateBuilder();
        Assert.True(builder.ExecutionContext.IsRunMode);

        await InitializeAsync(builder);
        await WaitForSendsAsync(1);

        Assert.Single(Sent);
    }

    [Fact]
    public async Task Publish_mode_does_not_report()
    {
        var outputPath = Directory.CreateTempSubdirectory("diagrid-usage-wiring-").FullName;
        try
        {
            var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
            {
                Args = ["--publisher", "manifest", "--output-path", outputPath],
            });
            Assert.False(builder.ExecutionContext.IsRunMode);

            await InitializeAsync(builder);
            await WaitForSendsAsync(1);

            Assert.Empty(Sent);
        }
        finally
        {
            Directory.Delete(outputPath, recursive: true);
        }
    }

    private static async Task InitializeAsync(IDistributedApplicationBuilder builder)
    {
        var project = builder.AddDiagridProject("usage-test");
        builder.Services.AddSingleton<IDiagridProvisioner, StopImmediatelyProvisioner>();

        using var app = builder.Build();
        var eventing = app.Services.GetRequiredService<IDistributedApplicationEventing>();
        var initialize = new InitializeResourceEvent(
            project.Resource,
            eventing,
            app.Services.GetRequiredService<ResourceLoggerService>(),
            app.Services.GetRequiredService<ResourceNotificationService>(),
            app.Services);

        // The provisioner stops the lifecycle handler on its first call, which is after the reporting call.
        await Assert.ThrowsAsync<StopException>(() => eventing.PublishAsync(initialize, CancellationToken.None));
    }

    private static async Task WaitForSendsAsync(int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (Sent.Count < expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        // Give an unexpected extra send a moment to show up.
        await Task.Delay(100);
    }

    private sealed class StopException : Exception;

    // Ends provisioning straight away, so nothing reaches the Diagrid CLI.
    private sealed class StopImmediatelyProvisioner : IDiagridProvisioner
    {
        public Task InitializeAsync(Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken) => throw new StopException();
        public Task UpsertSubscriptionAsync(string projectName, SubscriptionDescriptor descriptor, CancellationToken cancellationToken) => throw new StopException();
        public Task CreateProjectAsync(string projectName, ProjectDescriptor descriptor, CancellationToken cancellationToken) => throw new StopException();
        public Task UseProjectAsync(string projectName, CancellationToken cancellationToken) => throw new StopException();
        public Task<ProjectDetails?> TryGetProjectDetailsAsync(string projectName, CancellationToken cancellationToken) => throw new StopException();
        public Task<ProjectDetails> WaitForProjectReadyAsync(string projectName, TimeSpan timeout, CancellationToken cancellationToken) => throw new StopException();
        public Task CreateAppAsync(string name, string projectName, CancellationToken cancellationToken) => throw new StopException();
        public Task<AppDetails> GetAppDetailsAsync(string name, string projectName, CancellationToken cancellationToken) => throw new StopException();
        public Task CreateAgentAsync(string name, string projectName, CancellationToken cancellationToken) => throw new StopException();
        public Task<AppDetails> GetAgentDetailsAsync(string name, string projectName, CancellationToken cancellationToken) => throw new StopException();
        public Task UpsertComponentAsync(ComponentDescriptor descriptor, string projectName, bool isManagedServiceComponent, CancellationToken cancellationToken) => throw new StopException();
        public Task CreatePubSubAsync(string name, PubSubDescriptor options, CancellationToken cancellationToken) => throw new StopException();
        public Task CreateKvStoreAsync(string name, KvStoreDescriptor options, CancellationToken cancellationToken) => throw new StopException();
        public Task<bool> KvStoreExistsAsync(string name, string projectName, CancellationToken cancellationToken) => throw new StopException();
        public Task<bool> PubSubExistsAsync(string name, string projectName, CancellationToken cancellationToken) => throw new StopException();
    }
}

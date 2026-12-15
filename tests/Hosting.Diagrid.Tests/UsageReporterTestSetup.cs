using System.Runtime.CompilerServices;
using Diagrid.Aspire.Hosting.Telemetry;

namespace Hosting.Diagrid.Tests;

// Test processes must never send a real usage event, so reporting is switched off before any test runs.
/// <summary>What the module initializer left behind, so a test can prove reporting was off before any test ran.</summary>
internal static class UsageReporterDefaults
{
    internal static string? EndpointAtStartup { get; set; }
}

internal static class UsageReporterTestSetup
{
    [ModuleInitializer]
    internal static void DisableReporting()
    {
        UsageReporter.Endpoint = string.Empty;
        UsageReporter.Sender = static (_, _) => Task.CompletedTask;
        UsageReporterDefaults.EndpointAtStartup = UsageReporter.Endpoint;
    }
}

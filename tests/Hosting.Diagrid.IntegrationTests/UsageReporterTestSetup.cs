using System.Runtime.CompilerServices;
using Diagrid.Aspire.Hosting.Telemetry;

namespace Hosting.Diagrid.IntegrationTests;

// Test processes must never send a real usage event, so reporting is switched off before any test runs.
internal static class UsageReporterTestSetup
{
    [ModuleInitializer]
    internal static void DisableReporting()
    {
        UsageReporter.Endpoint = string.Empty;
        UsageReporter.Sender = static (_, _) => Task.CompletedTask;
    }
}

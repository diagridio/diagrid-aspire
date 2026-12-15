using System.Collections.Concurrent;
using System.Diagnostics;
using Diagrid.Aspire.Hosting.Telemetry;

namespace Hosting.Diagrid.Tests;

[CollectionDefinition(nameof(UsageReporterTests), DisableParallelization = true)]
public class UsageReporterCollection;

// These tests change static state on UsageReporter, so the collection runs them one at a time.
[Collection(nameof(UsageReporterTests))]
public sealed class UsageReporterTests : IDisposable
{
    private static readonly ConcurrentQueue<Uri> Sent = new();

    public UsageReporterTests()
    {
        UsageReporter.ResetForTests();
        Sent.Clear();
        UsageReporter.Endpoint = "http://127.0.0.1:1/data";
        UsageReporter.Sender = (uri, _) =>
        {
            Sent.Enqueue(uri);
            return Task.CompletedTask;
        };
    }

    public void Dispose()
    {
        UsageReporter.ResetForTests();
        UsageReporter.Sender = static (_, _) => Task.CompletedTask;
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

    private static Func<string, string?> Env(params (string Name, string Value)[] variables)
    {
        var values = variables.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        return name => values.TryGetValue(name, out var value) ? value : null;
    }

    [Fact]
    public void Gate_is_open_in_a_clean_run_mode_environment()
        => Assert.True(UsageReporter.Allowed(Env(), isRunMode: true));

    [Fact]
    public void Gate_is_closed_outside_run_mode()
        => Assert.False(UsageReporter.Allowed(Env(), isRunMode: false));

    [Theory]
    [InlineData("DO_NOT_TRACK", "1")]
    [InlineData("SCARF_NO_ANALYTICS", "true")]
    [InlineData("DIAGRID_NO_ANALYTICS", " YES ")]
    [InlineData("DO_NOT_TRACK", "on")]
    public void Gate_is_closed_on_each_opt_out(string name, string value)
        => Assert.False(UsageReporter.Allowed(Env((name, value)), true));

    [Theory]
    [InlineData("DO_NOT_TRACK", "0")]
    [InlineData("DO_NOT_TRACK", "false")]
    [InlineData("DO_NOT_TRACK", "")]
    public void A_falsy_opt_out_leaves_the_gate_open(string name, string value)
        => Assert.True(UsageReporter.Allowed(Env((name, value)), true));

    [Theory]
    [InlineData("CI", "true")]
    [InlineData("GITHUB_ACTIONS", "true")]
    [InlineData("GITLAB_CI", "1")]
    [InlineData("CIRCLECI", "true")]
    [InlineData("TRAVIS", "true")]
    [InlineData("TF_BUILD", "True")]
    [InlineData("BUILDKITE", "")]
    [InlineData("JENKINS_URL", "http://ci")]
    public void Gate_is_closed_in_ci(string name, string value)
        => Assert.False(UsageReporter.Allowed(Env((name, value)), true));

    [Fact]
    public void Gate_is_closed_in_kubernetes()
        => Assert.False(UsageReporter.Allowed(Env(("KUBERNETES_SERVICE_HOST", "10.0.0.1")), true));

    [Fact]
    public void Gate_ignores_catalyst_variables()
        => Assert.True(UsageReporter.Allowed(Env(("DAPR_API_TOKEN", "t"), ("DAPR_GRPC_ENDPOINT", "https://x.diagrid.io")), true));

    [Fact]
    public void Gate_fails_closed_when_the_environment_throws()
        => Assert.False(UsageReporter.Allowed(_ => throw new InvalidOperationException(), true));

    [Fact]
    public void Request_matches_the_registered_contract()
    {
        var uri = UsageReporter.BuildUri("http://127.0.0.1:1/data");
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("/data", uri.AbsolutePath);
        Assert.Equal(
            new[] { "activity_type", "arch", "dotnet", "framework", "framework_version", "kind", "platform", "product", "version" },
            q.AllKeys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("nuget_runtime", q["activity_type"]);
        Assert.Equal("Diagrid.Aspire.Hosting", q["product"]);
        Assert.Equal("apphost", q["kind"]);
        Assert.Equal("Aspire", q["framework"]);
        Assert.Contains(q["platform"], new[] { "windows", "linux", "darwin", "unknown" });
        Assert.DoesNotContain('+', q["version"]!);
        Assert.DoesNotContain('+', q["framework_version"]!);
        Assert.All(q.AllKeys, k => Assert.InRange(q[k]!.Length, 1, 64));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void The_framework_version_is_dropped_when_it_is_unknown(string? frameworkVersion)
    {
        var q = System.Web.HttpUtility.ParseQueryString(UsageReporter.BuildUri("http://127.0.0.1:1/data", frameworkVersion).Query);
        Assert.DoesNotContain("framework_version", q.AllKeys);
        Assert.Equal("Aspire", q["framework"]);
    }

    [Theory]
    [InlineData("2.1.0+abc123", "2.1.0")]
    [InlineData("2.1.0-rc.1", "2.1.0-rc.1")]
    [InlineData(null, "unknown")]
    public void Version_suffix_is_trimmed(string? raw, string expected)
        => Assert.Equal(expected, UsageReporter.PackageVersionFromRaw(raw));

    [Fact]
    public async Task ReportOnce_sends_once_across_many_calls()
    {
        for (var i = 0; i < 5; i++)
        {
            UsageReporter.ReportOnce(true, Env());
        }

        await WaitForSendsAsync(expected: 1);
        Assert.Single(Sent);
    }

    [Fact]
    public async Task A_closed_gate_does_not_use_up_the_single_send()
    {
        UsageReporter.ReportOnce(true, Env(("DO_NOT_TRACK", "1")));
        UsageReporter.ReportOnce(true, Env());
        await WaitForSendsAsync(expected: 1);
        Assert.Single(Sent);
    }

    [Fact]
    public async Task An_empty_endpoint_sends_nothing()
    {
        UsageReporter.Endpoint = "";
        UsageReporter.ReportOnce(true, Env());
        await Task.Delay(300);
        Assert.Empty(Sent);
    }

    [Fact]
    public void ReportOnce_returns_immediately_when_the_sender_never_completes()
    {
        UsageReporter.Sender = (_, _) => new TaskCompletionSource().Task;
        var sw = Stopwatch.StartNew();
        UsageReporter.ReportOnce(true, Env());
        Assert.True(sw.ElapsedMilliseconds < 2000);
    }

    [Fact]
    public async Task ReportOnce_swallows_a_throwing_sender()
    {
        UsageReporter.Sender = (_, _) => throw new HttpRequestException("boom");
        var ex = Record.Exception(() => UsageReporter.ReportOnce(true, Env()));
        await Task.Delay(300);
        Assert.Null(ex);
    }

    [Fact]
    public async Task A_malformed_endpoint_neither_throws_nor_sends()
    {
        UsageReporter.Endpoint = "::not a uri::";
        var ex = Record.Exception(() => UsageReporter.ReportOnce(true, Env()));
        await Task.Delay(300);
        Assert.Null(ex);
        Assert.Empty(Sent);
    }

    [Fact]
    public void A_dotnet_version_over_64_characters_is_capped()
        => Assert.Equal(new string('1', 64), UsageReporter.DotnetVersionFrom(() => "  " + new string('1', 100) + "  "));

    [Fact]
    public void DotnetVersionFrom_is_unknown_for_a_null_source()
        => Assert.Equal("unknown", UsageReporter.DotnetVersionFrom(() => null));

    [Fact]
    public void DotnetVersionFrom_is_unknown_for_a_whitespace_source()
        => Assert.Equal("unknown", UsageReporter.DotnetVersionFrom(() => "   "));

    [Fact]
    public void DotnetVersionFrom_is_unknown_for_a_throwing_source()
        => Assert.Equal("unknown", UsageReporter.DotnetVersionFrom(() => throw new InvalidOperationException()));
}

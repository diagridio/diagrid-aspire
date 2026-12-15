using Diagrid.Aspire.Hosting.Telemetry;

namespace Hosting.Diagrid.Tests;

public class UsageReporterTests
{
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
    [InlineData("2.1.0+abc123", "2.1.0")]
    [InlineData("2.1.0-rc.1", "2.1.0-rc.1")]
    [InlineData(null, "unknown")]
    public void Version_suffix_is_trimmed(string? raw, string expected)
        => Assert.Equal(expected, UsageReporter.PackageVersionFromRaw(raw));
}

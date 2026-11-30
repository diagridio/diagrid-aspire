using System.Text.RegularExpressions;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using CommunityToolkit.Aspire.Hosting.Dapr;
using Diagrid.Aspire.Hosting;
using Diagrid.Aspire.Test.AppHost;

namespace Hosting.Diagrid.Tests;

// These tests build the distributed application model and never run it: no DCP, no process, no diagrid CLI.
public class AppHostShapeTests
{
    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<DotnetProjectResource> Api) Build(bool useDiagrid)
    {
        var builder = DistributedApplication.CreateBuilder();
        return (builder, DemoWiring.Configure(builder, useDiagrid, RepoFile("TestApi", "TestApi.csproj")));
    }

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "diagrid-aspire.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine([dir.FullName, .. parts]);
    }

    private static string ComponentNameIn(string yamlPath)
    {
        var match = Regex.Match(File.ReadAllText(yamlPath), @"(?m)^metadata:\s*\r?\n\s+name:\s*(\S+)", RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"no metadata.name in {yamlPath}");
        return match.Groups[1].Value;
    }

    private static string OssSidecarResourcesDir(IResourceBuilder<DotnetProjectResource> api)
    {
        var sidecar = Assert.Single(api.Resource.Annotations.OfType<DaprSidecarAnnotation>());
        var options = Assert.Single(((IResource)sidecar.Sidecar).Annotations.OfType<DaprSidecarOptionsAnnotation>());
        return Assert.Single(options.Options!.ResourcesPaths);
    }

    // Mutation: drop the if/else (always wire one side) -> one of the two rows fails.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppHost_builds_under_both_switch_positions(bool useDiagrid)
    {
        var (builder, api) = Build(useDiagrid);

        Assert.Contains(builder.Resources, r => r.Name == "test-api");
        Assert.Equal(useDiagrid, builder.Resources.Any(r => r is DiagridProject));
        Assert.Equal(useDiagrid, !api.Resource.Annotations.OfType<DaprSidecarAnnotation>().Any());
    }

    // Mutation: ignore USE_DIAGRID in UseDiagridAsync() -> the true row sees no Diagrid project.
    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void The_USE_DIAGRID_setting_selects_the_side(string value, bool expectDiagrid)
    {
        var builder = DistributedApplication.CreateBuilder([$"USE_DIAGRID={value}"]);
        DemoWiring.Configure(builder, DemoWiring.UseDiagrid(builder), RepoFile("TestApi", "TestApi.csproj"));

        Assert.Equal(expectDiagrid, builder.Resources.Any(r => r is DiagridProject));
    }

    // The failure this whole effort exists to prevent: each side wired to a different component name. Compared
    // per kind (state vs pubsub), so a transposition cannot pass.
    // Mutation: rename either YAML component, or give WithDiagridKvStore/WithDiagridPubSub another name.
    [Fact]
    public void Both_sides_name_the_same_state_and_pubsub_components()
    {
        var (diagridBuilder, _) = Build(true);
        var diagrid = diagridBuilder.Resources.OfType<DiagridProject>().Single();
        var (_, ossApi) = Build(false);
        var resources = OssSidecarResourcesDir(ossApi);

        var ossState = ComponentNameIn(Path.Combine(resources, "kvstore.yaml"));
        var ossPubSub = ComponentNameIn(Path.Combine(resources, "pubsub.yaml"));

        Assert.Equal("kvstore", ossState);
        Assert.Equal("pubsub", ossPubSub);
        Assert.Equal([ossState], diagrid.KvStores.Keys);
        Assert.Equal([ossPubSub], diagrid.PubSubs.Keys);
        Assert.Equal(ossPubSub, Assert.Single(diagrid.Subscriptions).Value.Component);
    }

    // Each YAML file must declare the right component type for its name (a state store named "kvstore").
    // Mutation: swap the types in the two files.
    [Fact]
    public void The_oss_yaml_declares_a_state_store_and_a_pubsub()
    {
        var (_, api) = Build(false);
        var resources = OssSidecarResourcesDir(api);

        Assert.Contains("type: state.", File.ReadAllText(Path.Combine(resources, "kvstore.yaml")), StringComparison.Ordinal);
        Assert.Contains("type: pubsub.", File.ReadAllText(Path.Combine(resources, "pubsub.yaml")), StringComparison.Ordinal);
    }

    // Mutation: change the AppHost subscription route, or the TestApi route, independently.
    [Fact]
    public void TestApi_uses_the_component_names_and_serves_the_subscription_route()
    {
        var source = File.ReadAllText(RepoFile("TestApi", "Program.cs"));
        var (diagridBuilder, _) = Build(true);
        var subscription = Assert.Single(diagridBuilder.Resources.OfType<DiagridProject>().Single().Subscriptions).Value;

        Assert.Contains("const string StateStore = \"kvstore\";", source, StringComparison.Ordinal);
        Assert.Contains("const string PubSub = \"pubsub\";", source, StringComparison.Ordinal);
        Assert.Contains($"MapPost(\"{subscription.Route}\", ", source, StringComparison.Ordinal);
        Assert.Equal("orders", subscription.Topic);
        Assert.Contains("const string Topic = \"orders\";", source, StringComparison.Ordinal);

        // The literals appear only in the constant declarations, so every call must go through the constants.
        // Mutation: PublishEventAsync("pubsub2", ...) or SaveStateAsync("statestore2", ...) with a literal.
        foreach (var literal in new[] { "\"kvstore\"", "\"pubsub\"", "\"orders\"" })
        {
            Assert.Single(Regex.Matches(source, Regex.Escape(literal), RegexOptions.CultureInvariant));
        }
        // Positive pins that the constants are actually used (a literal-free call that ignores them still fails).
        Assert.Contains("PublishEventAsync(PubSub, Topic, ", source, StringComparison.Ordinal);
        Assert.Contains("SaveStateAsync(StateStore, ", source, StringComparison.Ordinal);
        Assert.Contains("GetStateAsync<Order?>(StateStore, ", source, StringComparison.Ordinal);
        Assert.Contains(".WithTopic(PubSub, Topic)", source, StringComparison.Ordinal);

        // The pitch: service code is identical on both sides, so it never looks at the switch or at the
        // hosting integration. Mutation: add a USE_DIAGRID / Configuration branch, or a
        // Diagrid.Aspire.Hosting reference, to TestApi.
        // Not "Diagrid" on its own: TestApi legitimately uses Diagrid.Aspire.Test.ServiceDefaults, so that
        // assertion would fail for a reason that has nothing to do with the pitch.
        Assert.DoesNotContain("USE_DIAGRID", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Diagrid.Aspire.Hosting", source, StringComparison.Ordinal);
    }

    // Workflows are durable through the managed workflows-state component; a second flagged store would make
    // which one backs workflows nondeterministic. The KV descriptor has no actor flag, so assert that no extra
    // user component was registered that could carry one.
    // Mutation: add a WithComponent state store to the Diagrid branch, or drop EnableManagedWorkflow.
    [Fact]
    public void Workflows_rely_on_the_managed_store_alone()
    {
        var (builder, _) = Build(true);
        var diagrid = builder.Resources.OfType<DiagridProject>().Single();

        Assert.True(diagrid.ProjectDescriptor.EnableManagedWorkflow);
        Assert.Empty(diagrid.Components);
    }

    private static List<WaitAnnotation> WaitsOnProject(IResource resource, DiagridProject project)
        => [.. resource.Annotations.OfType<WaitAnnotation>().Where(w => ReferenceEquals(w.Resource, project))];

    private static void AssertWaitsUntilHealthy(IResource resource, DiagridProject project)
    {
        var wait = Assert.Single(WaitsOnProject(resource, project));
        Assert.Equal(WaitType.WaitUntilHealthy, wait.WaitType);

        // WaitFor's two-argument overload leaves WaitBehavior unset, which means the host's default applies.
        // Aspire documents that default as WaitOnResourceUnavailable: keep waiting while the dependency is
        // unavailable, so it can recover. A Diagrid project that failed to provision has nothing to recover
        // to, so the dependent would sit in Waiting with no error and no cause. Ask for the other behaviour
        // explicitly rather than inheriting a default that suits restartable resources.
        Assert.Equal(WaitBehavior.StopOnResourceUnavailable, wait.WaitBehavior);
    }

    // Mutation: put WaitForCompletion back on either site -> the type is WaitForCompletion and this fails.
    // Mutation: drop the WaitBehavior argument from either site -> WaitBehavior is null and this fails.
    [Fact]
    public void App_and_proxy_wait_for_the_diagrid_project_to_be_running()
    {
        var (builder, api) = Build(true);
        var diagrid = builder.Resources.OfType<DiagridProject>().Single();
        var proxy = Assert.Single(builder.Resources, r => r.Name == "test-api-diagrid-proxy");

        AssertWaitsUntilHealthy(api.Resource, diagrid);
        AssertWaitsUntilHealthy(proxy, diagrid);
        Assert.Empty(diagrid.Annotations.OfType<HealthCheckAnnotation>());
    }

    [Fact]
    public void Every_app_on_one_project_waits_for_it()
    {
        var builder = DistributedApplication.CreateBuilder();
        var diagrid = builder.AddDiagridProject("shared-project");
        var first = builder.AddDotnetProject("first-api", RepoFile("TestApi", "TestApi.csproj")).WithDiagridApp(diagrid);
        var second = builder.AddDotnetProject("second-api", RepoFile("TestApi", "TestApi.csproj")).WithDiagridApp(diagrid);

        AssertWaitsUntilHealthy(first.Resource, diagrid.Resource);
        AssertWaitsUntilHealthy(second.Resource, diagrid.Resource);
        AssertWaitsUntilHealthy(Assert.Single(builder.Resources, r => r.Name == "first-api-diagrid-proxy"), diagrid.Resource);
        AssertWaitsUntilHealthy(Assert.Single(builder.Resources, r => r.Name == "second-api-diagrid-proxy"), diagrid.Resource);
    }

    [Fact]
    public void The_obsolete_catalyst_alias_wires_the_same_wait()
    {
        var builder = DistributedApplication.CreateBuilder();
        var diagrid = builder.AddDiagridProject("alias-project");
        var api = builder.AddDotnetProject("alias-api", RepoFile("TestApi", "TestApi.csproj"));
#pragma warning disable CS0618
        api.WithCatalystApp(diagrid);
#pragma warning restore CS0618

        AssertWaitsUntilHealthy(api.Resource, diagrid.Resource);
        AssertWaitsUntilHealthy(Assert.Single(builder.Resources, r => r.Name == "alias-api-diagrid-proxy"), diagrid.Resource);
    }
}

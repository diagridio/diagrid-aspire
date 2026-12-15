using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Diagrid.Aspire.Hosting.Cli;
using Diagrid.Aspire.Hosting.ComponentSpec;
using Diagrid.Aspire.Hosting.Model;
using Diagrid.Aspire.Hosting.Telemetry;
using Microsoft.Extensions.DependencyInjection;

namespace Diagrid.Aspire.Hosting;

public static partial class ResourceBuilderExtensions
{
    /// <summary>
    ///     The name <see cref="WithDiagridKvStore(IResourceBuilder{DiagridProject})"/> gives the store it creates.
    ///     It is <c>kvstore</c> because that is what the resource is in Diagrid. Expect to override it: the name has
    ///     to match the Dapr state store component your services already address, so pass your own with
    ///     <c>WithDiagridKvStore("your-name")</c>. The demo AppHost does exactly that.
    /// </summary>
    public const string SampleKvName = "kvstore";
    public const string SamplePubsubName = "pubsub";

    /// <summary>
    ///     Associates an Aspire orchestration to a Diagrid project.
    /// </summary>
    public static IResourceBuilder<DiagridProject> AddDiagridProject(this IDistributedApplicationBuilder applicationBuilder, string? customProjectName = null, ProjectDescriptor? descriptor = null)
    {
        applicationBuilder.Services.AddSingleton<IDiagridProvisioner, CliDiagridProvisioner>();

        var projectName = ResolveProjectName(customProjectName, Assembly.GetEntryAssembly()?.EntryPoint?.DeclaringType?.Namespace);

        // todo: Custom icon, support pending https://github.com/dotnet/aspire/issues/8684
        var diagridProject = applicationBuilder.AddResource(new DiagridProject
        {
            ProjectName = projectName,
            ProjectDescriptor = descriptor ?? new(),
        });

        diagridProject.WithAnnotation(new ResourceUrlAnnotation
        {
            Url = DashboardUrl(Environment.GetEnvironmentVariable(DiagridUrlVariable)),
            DisplayText = "Diagrid Console",
        });

        var isRunMode = applicationBuilder.ExecutionContext.IsRunMode;

        diagridProject.OnInitializeResource(async (resource, initializeResourceEvent, cancellationToken) =>
        {
            // Reports usage once per process, in the background. See Usage analytics in the readme for what is sent and how to turn it off.
            UsageReporter.ReportOnce(isRunMode);

            var eventing = initializeResourceEvent.Eventing;
            var services = initializeResourceEvent.Services;

            // note: This is necessary so that anything that has an outstanding .WaitFor will be notified.
            await eventing.PublishAsync(new BeforeResourceStartedEvent(resource, services), cancellationToken);

            await new DiagridLifecycleHandler(
                resource,
                initializeResourceEvent.Services.GetRequiredService<ResourceLoggerService>(),
                initializeResourceEvent.Services.GetRequiredService<ResourceNotificationService>(),
                initializeResourceEvent.Services.GetRequiredService<IDiagridProvisioner>()
            )
                .ProvisionDiagridAsync(cancellationToken);
        });

        return diagridProject;
    }

    private const string DiagridUrlVariable = "DIAGRID_URL";
    private const string DefaultApiUrl = "https://api.r1.diagrid.io/";

    /// <summary>
    ///     Uses the given name, else the entry point's namespace, and throws rather than inventing a name.
    /// </summary>
    internal static string ResolveProjectName(string? customProjectName, string? entryPointNamespace)
    {
        if (!string.IsNullOrWhiteSpace(customProjectName))
        {
            return customProjectName;
        }

        if (!string.IsNullOrWhiteSpace(entryPointNamespace))
        {
            return entryPointNamespace.Replace(".", "-").ToLowerInvariant();
        }

        throw new ArgumentException(
            "The Diagrid project name could not be inferred: the entry point has no namespace, which is the case for an AppHost "
            + "written with top-level statements. Pass a name explicitly, for example AddDiagridProject(\"my-project\").",
            nameof(customProjectName));
    }

    /// <summary>
    ///     Mirrors the Diagrid CLI's <c>ProductConsoleURL</c> for the <c>catalyst</c> product, driven by <c>DIAGRID_URL</c>
    ///     (default <c>https://api.r1.diagrid.io/</c>).
    /// </summary>
    internal static string DashboardUrl(string? apiUrl)
    {
        var url = string.IsNullOrWhiteSpace(apiUrl) ? DefaultApiUrl : apiUrl;
        var host = url.Contains("staging.diagrid.dev", StringComparison.Ordinal) ? "catalyst.staging.diagrid.dev"
            : url.Contains(".dev.diagrid.io", StringComparison.Ordinal) ? "catalyst.dev.diagrid.io"
            : url.Contains(".stg.diagrid.io", StringComparison.Ordinal) ? "catalyst.stg.diagrid.io"
            : url.Contains(".local.diagrid.io", StringComparison.Ordinal) || url.Contains(".7f000001.nip.io", StringComparison.Ordinal) ? "catalyst.local.diagrid.io"
            : "catalyst.diagrid.io";

        return $"https://{host}/admin/organization";
    }

    /// <summary>
    ///     Configures a resource to use Diagrid. Equivalent to <see cref="WithDiagridApp{TResource}"/>.
    /// </summary>
    public static IResourceBuilder<TResource> WithDiagrid<TResource>(this IResourceBuilder<TResource> resourceBuilder, IResourceBuilder<DiagridProject>? diagridProjectBuilder = null)
    where TResource : Resource, IResourceWithEnvironment, IResourceWithWaitSupport
        => resourceBuilder.WithDiagridApp(diagridProjectBuilder);

    /// <summary>
    ///     Configures a resource to run as a Diagrid app. Resources without an HTTP endpoint,
    ///     such as a workflow-only worker, are supported.
    /// </summary>
    /// <remarks>
    ///     Call this after the resource's HTTP endpoint is declared (for example <c>WithHttpEndpoint</c>). The endpoint is
    ///     read when this method runs, so an endpoint added afterwards is not seen and the proxy is started without
    ///     <c>--app-port</c>.
    /// </remarks>
    /// <exception cref="ArgumentException">The Aspire resource name is not a valid Diagrid name.</exception>
    public static IResourceBuilder<TResource> WithDiagridApp<TResource>(this IResourceBuilder<TResource> resourceBuilder, IResourceBuilder<DiagridProject>? diagridProjectBuilder = null)
    where TResource : Resource, IResourceWithEnvironment, IResourceWithWaitSupport
        => resourceBuilder.WithDiagridIdentity(IdentityKind.App, nameof(WithDiagridApp), diagridProjectBuilder);

    /// <summary>
    ///     Configures a resource to run as a Diagrid agent (<c>diagrid agent create</c>) rather than an app. The proxy
    ///     wiring is the same as for an app. Creating an agent provisions the agent registry itself, so the project does
    ///     not need to have been created with a managed KV store.
    /// </summary>
    /// <remarks>
    ///     Call this after the resource's HTTP endpoint is declared (for example <c>WithHttpEndpoint</c>). Agent support
    ///     depends on the Diagrid deployment: when it has no agent API, provisioning fails naming the resource.
    /// </remarks>
    /// <exception cref="ArgumentException">The Aspire resource name is not a valid Diagrid name.</exception>
    public static IResourceBuilder<TResource> WithDiagridAgent<TResource>(this IResourceBuilder<TResource> resourceBuilder, IResourceBuilder<DiagridProject>? diagridProjectBuilder = null)
    where TResource : Resource, IResourceWithEnvironment, IResourceWithWaitSupport
        => resourceBuilder.WithDiagridIdentity(IdentityKind.Agent, nameof(WithDiagridAgent), diagridProjectBuilder);

    private static IResourceBuilder<TResource> WithDiagridIdentity<TResource>(
        this IResourceBuilder<TResource> resourceBuilder,
        IdentityKind kind,
        string publicMethodName,
        IResourceBuilder<DiagridProject>? diagridProjectBuilder)
    where TResource : Resource, IResourceWithEnvironment, IResourceWithWaitSupport
    {
        DiagridNames.EnsureValidResourceName(resourceBuilder.Resource.Name);

        var applicationBuilder = resourceBuilder.ApplicationBuilder;
        var diagridProjects = applicationBuilder.EnsureDiagridResources();

        if (diagridProjects.Count > 1 && diagridProjectBuilder is null)
        {
            throw new InvalidOperationException($"Your Aspire orchestration has multiple Diagrid projects configured. Please specify which one to use when calling {publicMethodName}.");
        }

        diagridProjectBuilder ??= applicationBuilder.CreateResourceBuilder(diagridProjects.Single());

        resourceBuilder.WaitFor(diagridProjectBuilder, WaitBehavior.StopOnResourceUnavailable);

        EndpointReference? httpEndpoint = resourceBuilder.Resource is IResourceWithEndpoints resourceWithEndpoints
            ? resourceWithEndpoints.GetEndpoints().FirstOrDefault((endpoint) => endpoint.IsHttp)
            : null;

        var proxyName = $"{resourceBuilder.Resource.Name}-diagrid-proxy";
        IResourceBuilder<ExecutableResource> diagridProxy;

        try
        {
            diagridProxy = applicationBuilder.AddExecutable(
                proxyName,
                "diagrid",
                applicationBuilder.AppHostDirectory,
                BuildDevRunArgs(diagridProjectBuilder.Resource.ProjectName, resourceBuilder.Resource.Name, httpEndpoint)
            );
        }
        catch (ArgumentException ex)
        {
            // Aspire limits resource names to 64 characters, and the proxy name adds a suffix to the resource's own.
            // Name the resource the developer typed rather than the proxy they never see.
            throw new ArgumentException(
                $"The Aspire resource '{resourceBuilder.Resource.Name}' is too long to use with Diagrid: Diagrid runs it behind a proxy "
                + $"resource named '{proxyName}', which Aspire rejects ({ex.Message}). Shorten the resource name.",
                nameof(resourceBuilder),
                ex);
        }

        diagridProxy.WaitFor(diagridProjectBuilder, WaitBehavior.StopOnResourceUnavailable);

        resourceBuilder
            .WaitFor(diagridProxy)
            .WithChildRelationship(diagridProxy);

        diagridProjectBuilder.Resource.Identities[resourceBuilder.Resource] = new(kind, new());

        resourceBuilder.WithEnvironment(async (context) =>
        {
            var applicationModel = (DistributedApplicationModel)context.ExecutionContext.Services
                .GetRequiredService(typeof(DistributedApplicationModel));

            var diagridProject = applicationModel.Resources.FirstOrDefault((resource) => resource is DiagridProject) as DiagridProject
                ?? throw new InvalidOperationException("This project is missing a Diagrid project resource.");

            var appDetails = await diagridProject.Identities[resourceBuilder.Resource].Details.Task;

            context.EnvironmentVariables["DAPR_GRPC_ENDPOINT"] = await diagridProject.GrpcEndpoint.Task;
            context.EnvironmentVariables["DAPR_HTTP_ENDPOINT"] = await diagridProject.HttpEndpoint.Task;
            context.EnvironmentVariables["DAPR_API_TOKEN"] = appDetails.ApiToken;
        });

        return resourceBuilder;
    }

    /// <summary>
    ///     Builds the <c>diagrid dev run</c> arguments. <c>--app-port</c> is omitted when the resource has no
    ///     HTTP endpoint, as for a workflow-only worker.
    /// </summary>
    internal static object[] BuildDevRunArgs(string projectName, string id, EndpointReference? httpEndpoint)
    {
        var args = new List<object>
        {
            "dev", "run",
            "--no-color=true",
            "--approve",
            "--project", projectName,
            "--id", id,
        };

        if (httpEndpoint is not null)
        {
            args.Add("--app-port");
            args.Add(httpEndpoint.Property(EndpointProperty.Port));
        }

        args.Add("--skip-managed-kv");
        args.Add("--skip-managed-pubsub");

        return args.ToArray();
    }

    public static IResourceBuilder<TResource> WithSubscription<TResource>(
        this IResourceBuilder<TResource> resourceBuilder,
        string name,
        string component,
        string topic,
        string route
    ) where TResource : Resource, IResourceWithEnvironment, IResourceWithWaitSupport
        => resourceBuilder.WithSubscription(name, component, topic, route, bulk: false, bulkMaxMessagesCount: null, bulkMaxAwaitDuration: null);

    /// <summary>
    ///     Adds a subscription that delivers messages in bulk.
    /// </summary>
    /// <param name="resourceBuilder">The resource that subscribes.</param>
    /// <param name="name">The Diagrid subscription name; must be unique in the project.</param>
    /// <param name="component">The pub/sub component.</param>
    /// <param name="topic">The topic to subscribe to.</param>
    /// <param name="route">The HTTP route on the resource that each message is delivered to.</param>
    /// <param name="bulk">Whether to enable bulk subscription.</param>
    /// <param name="bulkMaxMessagesCount">The most messages in one bulk delivery, or null for the Diagrid default.</param>
    /// <param name="bulkMaxAwaitDuration">The longest to wait for a bulk delivery to fill, or null for the Diagrid default.</param>
    /// <typeparam name="TResource">The Aspire resource type being configured.</typeparam>
    public static IResourceBuilder<TResource> WithSubscription<TResource>(
        this IResourceBuilder<TResource> resourceBuilder,
        string name,
        string component,
        string topic,
        string route,
        bool bulk,
        int? bulkMaxMessagesCount,
        TimeSpan? bulkMaxAwaitDuration
    ) where TResource : Resource, IResourceWithEnvironment, IResourceWithWaitSupport
    {
        var applicationBuilder = resourceBuilder.ApplicationBuilder;
        var diagridProject = applicationBuilder
            .EnsureDiagridResources()
            .FirstOrDefault(project => project.Identities.Any(app => app.Key == resourceBuilder.Resource))
            ?? throw new InvalidOperationException("This resource is not associated with a Diagrid project.");
        var appName = resourceBuilder.Resource.Name;

        // Same app, component and topic is a duplicate whatever it is named: two subscriptions would deliver the topic twice.
        var duplicate = diagridProject.Subscriptions.Values.FirstOrDefault(existing =>
            existing.Scopes.Contains(appName) && existing.Component == component && existing.Topic == topic);

        if (duplicate is not null)
        {
            throw new ArgumentException(
                $"The app '{appName}' already subscribes to topic '{topic}' on component '{component}' (subscription '{duplicate.Name}'). "
                + "Each app, component and topic combination can have only one subscription.",
                nameof(topic));
        }

        if (diagridProject.Subscriptions.TryGetValue(name, out var clash))
        {
            throw new ArgumentException(
                $"The subscription name '{name}' is already used for topic '{clash.Topic}' on component '{clash.Component}'; "
                + $"it cannot also be used for app '{appName}', component '{component}', topic '{topic}'. Give one of them a different name.",
                nameof(name));
        }

        diagridProject.Subscriptions.Add(name, new()
        {
            Name = name,
            Component = component,
            Topic = topic,
            Route = route,
            Scopes =
            [
                appName,
            ],
            Bulk = bulk,
            BulkMaxMessagesCount = bulkMaxMessagesCount,
            BulkMaxAwaitDuration = bulkMaxAwaitDuration,
        });

        return resourceBuilder;
    }

    /// <summary>
    ///     Adds a subscription to the sample pubsub component and service.
    /// </summary>
    /// <typeparam name="TResource"></typeparam>
    public static IResourceBuilder<TResource> WithSubscription<TResource>(this IResourceBuilder<TResource> resourceBuilder, string topic, string path)
    where TResource : Resource, IResourceWithEnvironment, IResourceWithWaitSupport
    {
        // The topic is part of the name: two topics on one app must not collide on the project's subscription names.
        var name = DiagridNames.SubscriptionName(resourceBuilder.Resource.Name, SamplePubsubName, topic);

        return resourceBuilder.WithSubscription(name, SamplePubsubName, topic, path);
    }

    /// <summary>
    ///     Adds a weakly-typed component to the Diagrid project.
    /// </summary>
    public static IResourceBuilder<DiagridProject> WithComponent(
        this IResourceBuilder<DiagridProject> diagridProject,
        string name,
        string type,
        IDictionary<string, object?> metadata,
        IList<string> scopes
    )
    {
        diagridProject.Resource.Components.Add(name, new()
        {
            Name = name,
            Type = type,
            Scopes = scopes,
            Metadata = metadata,
        });

        return diagridProject;
    }

    /// <summary>
    ///     Adds a strongly-typed component to the Diagrid project.
    /// </summary>
    /// <typeparam name="TMetadata"></typeparam>
    /// <exception cref="Exception"></exception>
    public static IResourceBuilder<DiagridProject> WithComponent<TMetadata>(
        this IResourceBuilder<DiagridProject> diagridProject,
        string name,
        IDiagridComponent<TMetadata> component
    )
    {
        var metadataSerializerOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        var serialized = JsonSerializer.Serialize(component.Metadata, metadataSerializerOptions);
        var metadata = JsonSerializer.Deserialize<Dictionary<string, object?>>(serialized, metadataSerializerOptions)
            ?? throw new InvalidOperationException("Failed to prepare component metadata.");

        diagridProject.Resource.Components.Add(name, new()
        {
            Name = name,
            Type = component.Type,
            Scopes = component.Scopes,
            Metadata = metadata,
        });

        return diagridProject;
    }

    /// <summary>
    ///     Adds a sample Diagrid-managed pubsub to the Diagrid project. The Diagrid CLI creates its fronting
    ///     component; this does not add one.
    ///     <br /><br />
    ///     This overload is useful for demos and quick prototyping, it's recommended to use the full overload for your projects.
    ///     <br /><br />
    ///     See: <see cref="WithDiagridPubSub(IResourceBuilder{DiagridProject}, string, IList{string}?)"/> 
    /// </summary>
    public static IResourceBuilder<DiagridProject> WithDiagridPubSub(this IResourceBuilder<DiagridProject> diagridProject)
    {
        // `pubsub create` creates the fronting component itself; registering one here would conflict.
        return diagridProject.WithDiagridPubSub(SamplePubsubName);
    }

    /// <summary>
    ///     Adds a Diagrid-managed PubSub to the Diagrid project.
    ///     <br /><br />
    ///     The Diagrid CLI creates the fronting component, named after the store, so this does not add one.
    /// </summary>
    public static IResourceBuilder<DiagridProject> WithDiagridPubSub(
        this IResourceBuilder<DiagridProject> diagridProject,
        string name,
        IList<string>? scopes = null
    )
    {
        if (
        diagridProject.Resource.PubSubs.ContainsKey(name)
        || diagridProject.Resource.KvStores.ContainsKey(name)
        )
        {
            throw new InvalidOperationException("Diagrid service names must be unique.");
        }

        var pubSub = new PubSubDescriptor
        {
            Project = diagridProject.Resource.ProjectName,
            Scopes = scopes ?? [],
        };

        diagridProject.Resource.PubSubs.Add(name, pubSub);

        return diagridProject;
    }

    /// <summary>
    ///     Adds a sample Diagrid-managed KV store to the Diagrid project. The Diagrid CLI creates its fronting
    ///     component; this does not add one, and it does not set actorStateStore.
    ///     <br /><br />
    ///     This overload is useful for demos and quick prototyping, it's recommended to use the full overload for your projects.
    ///     <br /><br />
    ///     See: <see cref="WithDiagridKvStore(IResourceBuilder{DiagridProject}, string, IList{string}?)"/>
    /// </summary>
    public static IResourceBuilder<DiagridProject> WithDiagridKvStore(this IResourceBuilder<DiagridProject> diagridProject)
    {
        // `kv create` creates the fronting component itself; registering one here would conflict. It does not
        // claim actorStateStore either (the managed workflow state store does); set it explicitly through
        // DiagridStateStore.ActorStateStore if needed.
        return diagridProject.WithDiagridKvStore(SampleKvName);
    }

    /// <summary>
    ///     Adds a Diagrid-managed KV store to the Diagrid project.
    ///     <br /><br />
    ///     The Diagrid CLI creates the fronting component, named after the store, so this does not add one.
    /// </summary>
    public static IResourceBuilder<DiagridProject> WithDiagridKvStore(
        this IResourceBuilder<DiagridProject> diagridProject,
        string name,
        IList<string>? scopes = null
    )
    {
        if (
            diagridProject.Resource.PubSubs.ContainsKey(name)
            || diagridProject.Resource.KvStores.ContainsKey(name)
        )
        {
            throw new InvalidOperationException("Diagrid service names must be unique.");
        }

        var kvStore = new KvStoreDescriptor
        {
            Project = diagridProject.Resource.ProjectName,
            Scopes = scopes ?? [],
        };

        diagridProject.Resource.KvStores.Add(name, kvStore);

        return diagridProject;
    }

    /// <summary>
    ///     Ensures the user has configured a Diagrid project as part of their orchestration.
    /// </summary>
    /// <exception cref="Exception"></exception>
    internal static IList<DiagridProject> EnsureDiagridResources(this IDistributedApplicationBuilder applicationBuilder)
    {
        var diagridProjectResources = applicationBuilder.Resources
            .Where((resource) => resource is DiagridProject)
            .Cast<DiagridProject>()
            .ToList();

        if (diagridProjectResources.Count == 0)
        {
            throw new InvalidOperationException($"Remember to configure your Diagrid project by calling {nameof(AddDiagridProject)}.");
        }

        return diagridProjectResources;
    }
}

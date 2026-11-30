namespace Diagrid.Aspire.Hosting.Model;

/// <remarks>
/// Every property here applies only when the project is created: EnableManagedWorkflow, Region, RegionGroup,
/// DeployManagedKv, DeployManagedPubsub, GlobalIdMaxBodySize, EnableWorkflowHistorySigning and
/// DisableAppTunnels. Provisioning passes --ignore-if-exists and never runs `project update`, so against a
/// project that already exists they are silently ignored: the call succeeds and nothing changes. This matters
/// most for EnableWorkflowHistorySigning, which cannot be changed after creation.
/// </remarks>
public record ProjectDescriptor
{
    /// <summary>
    /// Create-time only. Leave it unset to take the CLI's default, which from 1.119.0 is a Diagrid-managed
    /// workflow store wherever the region supports workflows. Set it to false to create the project without
    /// one, which needs CLI 1.119.0 or newer and means bringing your own transactional state store for
    /// workflows. Before 2.0 this was a plain bool whose false was indistinguishable from unset.
    /// </summary>
    public bool? EnableManagedWorkflow { get; init; }

    /// <summary>Region to create the project in (--region). Mutually exclusive with <see cref="RegionGroup"/>.</summary>
    public string? Region { get; init; }

    /// <summary>Region group to create the project in (--region-group). Mutually exclusive with <see cref="Region"/>.</summary>
    public string? RegionGroup { get; init; }

    /// <summary>Create-time only: deploy a managed key-value store with the project.</summary>
    public bool DeployManagedKv { get; init; }

    /// <summary>Create-time only: deploy a managed pub/sub with the project.</summary>
    public bool DeployManagedPubsub { get; init; }

    /// <summary>Project-level global id max body size (--global-id-max-body-size), e.g. "8Mi".</summary>
    public string? GlobalIdMaxBodySize { get; init; }

    /// <summary>Create-time only and irreversible; sent only when explicitly set.</summary>
    public bool? EnableWorkflowHistorySigning { get; init; }

    public bool DisableAppTunnels { get; init; }
}

namespace Diagrid.Aspire.Hosting.Cli.Options;

public record CreateProjectOptions
{
    public string? Region { get; init; }

    public string? RegionGroup { get; init; }

    public string? GlobalIdMaxBodySize { get; init; }

    public bool? EnableWorkflowHistorySigning { get; init; }

    public bool DeployManagedPubsub { get; init; }

    public bool DeployManagedKv { get; init; }

    /// <summary>
    /// Create-time only. Null sends neither flag and takes the CLI's own default, which from 1.119.0 is a
    /// Diagrid-managed workflow store wherever the region supports workflows. True sends
    /// <c>--enable-managed-workflow</c>, which is hidden from help but still parses. False sends
    /// <c>--disable-managed-workflow</c>, which needs CLI 1.119.0 or newer. The CLI marks the two mutually
    /// exclusive, so only one is ever sent.
    /// </summary>
    public bool? EnableManagedWorkflow { get; init; }

    public bool Wait { get; init; } = true;
    public bool IgnoreIfExists { get; init; } = true;
    public bool Use { get; init; }
    public bool DisableAppTunnels { get; init; }
}

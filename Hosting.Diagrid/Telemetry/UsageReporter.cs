using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Diagrid.Aspire.Hosting.Telemetry;

/// <summary>
/// Anonymous usage reporting for this package: decides whether an event may be sent and builds its
/// request. Reports the package version and the host platform only; no application data is collected.
/// </summary>
internal static class UsageReporter
{
    /// <summary>The endpoint events are sent to. No API key: nothing secret ships in the package.</summary>
    internal const string DefaultEndpoint = "https://telemetry.diagrid.io/data";

    private const string Product = "Diagrid.Aspire.Hosting";
    private const int MaxDimensionLength = 64;

    // The cross-ecosystem "do not track" convention, Scarf's variable, and a Diagrid-specific opt-out.
    private static readonly string[] OptOutEnvironmentVariables =
    [
        "DO_NOT_TRACK",
        "SCARF_NO_ANALYTICS",
        "DIAGRID_NO_ANALYTICS",
    ];

    // "CI" is the convention most vendors follow. The rest cover vendors that set their own flag but not "CI".
    private static readonly string[] CiTruthyEnvironmentVariables =
    [
        "CI",
        "GITHUB_ACTIONS",
        "GITLAB_CI",
        "CIRCLECI",
        "TRAVIS",
        "TF_BUILD",
    ];

    // Vendors that set a value rather than a flag. Presence is enough.
    private static readonly string[] CiPresenceEnvironmentVariables =
    [
        "BUILDKITE",
        "JENKINS_URL",
    ];

    private static readonly HashSet<string> TruthyValues = new(StringComparer.Ordinal)
    {
        "1",
        "true",
        "yes",
        "on",
    };

    /// <summary>
    /// Returns <see langword="true"/> when an event may be sent: run mode, no opt-out, not CI and not
    /// Kubernetes. Anything that cannot be determined counts as closed.
    /// </summary>
    internal static bool Allowed(Func<string, string?> getEnvironmentVariable, bool isRunMode)
    {
        try
        {
            if (!isRunMode)
            {
                return false;
            }

            if (OptOutEnvironmentVariables.Any(name => IsTruthy(getEnvironmentVariable(name))))
            {
                return false;
            }

            if (CiTruthyEnvironmentVariables.Any(name => IsTruthy(getEnvironmentVariable(name))))
            {
                return false;
            }

            if (CiPresenceEnvironmentVariables.Any(name => getEnvironmentVariable(name) is not null))
            {
                return false;
            }

            return string.IsNullOrEmpty(getEnvironmentVariable("KUBERNETES_SERVICE_HOST"));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Builds the request URI: the registered <c>nuget_runtime</c> keys only, sorted and percent-encoded.</summary>
    internal static Uri BuildUri(string endpoint)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["activity_type"] = "nuget_runtime",
            ["product"] = Product,
            ["version"] = PackageVersionFrom(typeof(UsageReporter).Assembly),
            ["dotnet"] = DotnetVersionFrom(() => Environment.Version.ToString()),
            ["platform"] = DetectOperatingSystem(),
            ["arch"] = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            ["kind"] = "apphost",
            ["framework"] = "Aspire",
            ["framework_version"] = PackageVersionFrom(typeof(global::Aspire.Hosting.DistributedApplication).Assembly),
        };

        return new Uri($"{endpoint}?{EncodeQuery(parameters)}");
    }

    /// <summary>
    /// The informational version of <paramref name="assembly"/> (build metadata after '+' trimmed,
    /// prerelease kept), or <c>"unknown"</c>. Never throws.
    /// </summary>
    internal static string PackageVersionFrom(Assembly? assembly)
    {
        try
        {
            return assembly is null ? "unknown" : CleanInformationalVersion(assembly) ?? "unknown";
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    /// <summary><see cref="PackageVersionFrom"/> for a raw informational-version string.</summary>
    internal static string PackageVersionFromRaw(string? raw) => CleanVersionString(raw) ?? "unknown";

    /// <summary>
    /// The runtime version from <paramref name="source"/>, trimmed and capped, or <c>"unknown"</c> when
    /// the source returns null or whitespace, or throws.
    /// </summary>
    internal static string DotnetVersionFrom(Func<string?> source)
    {
        try
        {
            var value = source();
            return string.IsNullOrWhiteSpace(value) ? "unknown" : Clean(value);
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private static string? CleanInformationalVersion(Assembly assembly) =>
        CleanVersionString(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    private static string? CleanVersionString(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var plusIndex = raw.IndexOf('+', StringComparison.Ordinal);
        var version = plusIndex >= 0 ? raw[..plusIndex] : raw;
        return string.IsNullOrEmpty(version) ? null : version;
    }

    private static string DetectOperatingSystem()
    {
        if (OperatingSystem.IsWindows())
        {
            return "windows";
        }

        if (OperatingSystem.IsLinux())
        {
            return "linux";
        }

        if (OperatingSystem.IsMacOS())
        {
            return "darwin";
        }

        return "unknown";
    }

    // Sorts by key and percent-encodes each name and value, so a hostile value such as "a&b=c" stays one parameter.
    private static string EncodeQuery(Dictionary<string, string> parameters) =>
        string.Join(
            "&",
            parameters
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(Clean(pair.Value))}"));

    private static bool IsTruthy(string? value) => value is not null && TruthyValues.Contains(value.Trim().ToLowerInvariant());

    private static string Clean(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length > MaxDimensionLength ? trimmed[..MaxDimensionLength] : trimmed;
    }
}

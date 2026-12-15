using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Diagrid.Aspire.Hosting.Telemetry;

/// <summary>
/// Usage reporting for this package: decides whether an event may be sent and builds its request.
/// See Usage analytics in the readme for what is sent and how to turn it off.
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

    // Lazy, so a failure creating the client cannot surface as a type initializer error.
    private static readonly Lazy<HttpClient> Client = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(1) });

    private static int SendClaimed;

    private static readonly HashSet<string> TruthyValues = new(StringComparer.Ordinal)
    {
        "1",
        "true",
        "yes",
        "on",
    };

    /// <summary>The endpoint events are sent to. An empty value turns reporting off.</summary>
    internal static string Endpoint { get; set; } = DefaultEndpoint;

    /// <summary>Replaces the HTTP send when set. Used by tests.</summary>
    internal static Func<Uri, CancellationToken, Task>? Sender { get; set; }

    /// <summary>Reads the environment for <see cref="ReportOnce(bool)"/>. Tests replace it so they do not depend on the real environment.</summary>
    internal static Func<string, string?> EnvironmentReader { get; set; } = Environment.GetEnvironmentVariable;

    /// <summary>Sends the usage event at most once per process, in the background, if the gate is open.</summary>
    internal static void ReportOnce(bool isRunMode)
    {
#pragma warning disable CA1031 // Reporting must never affect the caller, so every failure is swallowed.
        try
        {
            ReportOnce(isRunMode, EnvironmentReader);
        }
        catch (Exception)
        {
            // Nothing to do: a failed report is not worth surfacing.
        }
#pragma warning restore CA1031
    }

    internal static void ReportOnce(bool isRunMode, Func<string, string?> getEnvironmentVariable)
    {
#pragma warning disable CA1031 // Reporting must never affect the caller, so every failure is swallowed.
        try
        {
            var endpoint = Endpoint;
            if (string.IsNullOrEmpty(endpoint) || !Allowed(getEnvironmentVariable, isRunMode))
            {
                return;
            }

            // Claimed after the gate, so a closed gate does not use up the single send.
            if (Interlocked.CompareExchange(ref SendClaimed, 1, 0) != 0)
            {
                return;
            }

            var send = Sender;
            _ = Task.Run(async () =>
            {
                try
                {
                    var uri = BuildUri(endpoint);
                    if (send is not null)
                    {
                        await send(uri, CancellationToken.None).ConfigureAwait(false);
                        return;
                    }

                    using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                    request.Headers.TryAddWithoutValidation("User-Agent", $"{Product}/{PackageVersionFrom(typeof(UsageReporter).Assembly)}");
                    using var response = await Client.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Nothing to do: a failed report is not worth surfacing.
                }
            });
        }
        catch (Exception)
        {
            // Nothing to do: a failed report is not worth surfacing.
        }
#pragma warning restore CA1031
    }

    /// <summary>Clears the once-flag and turns sending off until a test sets <see cref="Endpoint"/> and <see cref="Sender"/>.</summary>
    internal static void ResetForTests()
    {
        Endpoint = string.Empty;
        Sender = null;
        EnvironmentReader = Environment.GetEnvironmentVariable;
        Interlocked.Exchange(ref SendClaimed, 0);
    }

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
    internal static Uri BuildUri(string endpoint) =>
        BuildUri(endpoint, FrameworkVersionFrom(typeof(global::Aspire.Hosting.DistributedApplication).Assembly));

    /// <summary>The Aspire version is left out of the request when it is null or empty.</summary>
    internal static Uri BuildUri(string endpoint, string? frameworkVersion)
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
        };

        if (!string.IsNullOrWhiteSpace(frameworkVersion))
        {
            parameters["framework_version"] = frameworkVersion;
        }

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

    /// <summary>Like <see cref="PackageVersionFrom"/> but <see langword="null"/> instead of <c>"unknown"</c>. Never throws.</summary>
    internal static string? FrameworkVersionFrom(Assembly? assembly)
    {
        try
        {
            return assembly is null ? null : CleanInformationalVersion(assembly);
        }
        catch (Exception)
        {
            return null;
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

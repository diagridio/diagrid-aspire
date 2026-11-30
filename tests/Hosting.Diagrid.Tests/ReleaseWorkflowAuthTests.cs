namespace Hosting.Diagrid.Tests;

public class ReleaseWorkflowAuthTests
{
    // The push authenticates with a key minted from the job's own OIDC token and valid for an hour, not
    // with a key stored in this repo. The stored one is what this replaced: nuget.org keys expire, and
    // the expiry surfaces at the last step of a release that has already been tagged. That is how 2.0.0
    // was lost on 28 October 2026, with a 403 after the pack and the tests had passed.
    //
    // Asserted line by line rather than against the whole file, because this suite also runs on
    // windows-latest, where a literal \n would not match a CRLF checkout.
    [Fact]
    public void TheReleasePushUsesAShortLivedKeyAndKeepsNoStoredOne()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "packaging", "release.yaml"));

        var push = lines.Single(l => l.Contains("dotnet nuget push", StringComparison.Ordinal));
        Assert.Contains("steps.nuget_login.outputs.NUGET_API_KEY", push, StringComparison.Ordinal);
        Assert.DoesNotContain(lines, l => l.Contains("secrets.NUGET_API_KEY", StringComparison.Ordinal));

        // Without this the job has no OIDC token, and the token exchange has nothing to exchange.
        Assert.Contains(lines, l => l.Trim().StartsWith("id-token: write", StringComparison.Ordinal));

        // Every action in this workflow is pinned by commit SHA. The one that mints a publishing key is
        // the last place that should float on a mutable tag.
        var login = lines.Single(l => l.Contains("uses: NuGet/login@", StringComparison.Ordinal));
        Assert.Matches(@"uses: NuGet/login@[0-9a-f]{40} # v\d+\.\d+\.\d+", login);
    }

    // A dispatch run packs and uploads an artifact; it must not mint a publishing key. The login step ran on
    // dispatch for exactly as long as it took to prove the trusted publishing policy without publishing, before
    // the first release under it. Keeping that open afterwards means anyone who can press "Run workflow" can
    // mint a key that publishes under the Diagrid account.
    [Fact]
    public void ADispatchRunCannotMintAPublishingKey()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "packaging", "release.yaml"));

        Assert.DoesNotContain(
            lines,
            l => l.Contains("if:", StringComparison.Ordinal)
                && l.Contains("workflow_dispatch", StringComparison.Ordinal));

        // The gate the key-minting steps share with the push: only a release event publishes.
        var gated = lines.Count(l => l.Trim() == "if: steps.choose_version.outputs.publish == 'true'");
        Assert.Equal(3, gated);
    }
}

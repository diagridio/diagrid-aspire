using System.Security.Cryptography;
using System.Xml.Linq;

namespace Hosting.Diagrid.Tests;

public class PackageIconTests
{
    // A PackageIcon whose value does not match an archive entry packs cleanly and renders nothing on
    // nuget.org, which is how every published version ended up with a default icon. The csproj is read
    // as data from the test output, the way the fixtures are, so the assertion survives the output-path
    // differences between the three target frameworks.
    [Fact]
    public void PackageIconPathHasNoLeadingSlashAndIsPacked()
    {
        var csproj = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "packaging", "Hosting.Diagrid.csproj"));
        var icon = csproj.Descendants("PackageIcon").Single().Value;

        Assert.False(icon.StartsWith('/'), "PackageIcon must not start with '/': nuget.org cannot resolve it and the package renders a default icon.");
        Assert.Equal("logo.png", icon);

        var packaged = csproj.Descendants("None").Concat(csproj.Descendants("Content"))
            .Where(e => (string?)e.Attribute("Pack") == "true")
            .Select(e => ((string?)e.Attribute("PackagePath") ?? string.Empty, (string?)e.Attribute("Include") ?? string.Empty));

        // Both halves matter: the archive entry path comes from PackagePath, so packing the right file to
        // "icons/" would make the nuspec's logo.png unresolvable again while an Include-only check stayed green.
        Assert.Contains(packaged, p => p.Item2.EndsWith(icon, StringComparison.Ordinal) && (p.Item1 == "/" || p.Item1.Length == 0));
    }

    // Every Diagrid package should carry the icon shown at https://www.nuget.org/profiles/Diagrid, so that a
    // reader scanning nuget.org sees one mark rather than four. Pinned by content, because the ways this has
    // drifted before were all silent: a package shipping the transparent mark whose dark D vanishes against a
    // white page, a 39x40 thumbnail scaled up into a blur, a near-square that is not square. Changing the
    // brand icon means changing this hash, which is the point.
    [Fact]
    public void TheIconIsTheOneOnTheDiagridNuGetProfile()
    {
        const string profileIcon = "e8cd870fed329c15809a256e179a62c93c61d98d657040287a6fcd7cf2268c2f";

        var png = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "packaging", "logo.png"));

        Assert.Equal(profileIcon, Convert.ToHexString(SHA256.HashData(png)).ToLowerInvariant());
    }
}

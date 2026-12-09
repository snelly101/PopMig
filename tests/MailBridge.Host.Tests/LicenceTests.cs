using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace MailBridge.Host.Tests;

/// <summary>
/// docs/third-party-licences.md is shipped in licences\ next to the licence texts in docs/third-party/.
/// These tests fail when a package is added or its version changes without the list and the texts
/// being brought up to date.
/// </summary>
public class ThirdPartyLicenceTests
{
    private sealed record Row(string Package, string Version, string Line);

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Directory.Packages.props"))) return directory.FullName;
        }
        throw new InvalidOperationException("The repository root was not found above " + AppContext.BaseDirectory);
    }

    /// <summary>The first two cells of every table row of the list: package and version.</summary>
    private static Dictionary<string, Row> Rows(string root)
    {
        var rows = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadAllLines(Path.Combine(root, "docs", "third-party-licences.md")))
        {
            if (!line.StartsWith('|')) continue;
            var cells = line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            if (cells.Length < 3 || cells[0] is "Package" or "Component" or "Tool" || cells[0].StartsWith("---", StringComparison.Ordinal)) continue;
            Assert.False(rows.ContainsKey(cells[0]), $"{cells[0]} is listed twice in docs/third-party-licences.md");
            rows[cells[0]] = new Row(cells[0], cells[1], line);
        }
        return rows;
    }

    private static IEnumerable<(string Package, string Version)> PinnedPackages(string root) =>
        XDocument.Load(Path.Combine(root, "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Select(e => ((string)e.Attribute("Include")!, (string)e.Attribute("Version")!));

    /// <summary>Every package (direct or transitive) in the lock files of the projects that are published.</summary>
    private static Dictionary<string, string> ShippedPackages(string root)
    {
        var shipped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var projects = File.ReadAllLines(Path.Combine(root, "scripts", "publish-projects.txt"))
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split('|')[0].Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.NotEmpty(projects);
        foreach (var project in projects)
        {
            var lockFile = Path.Combine(root, Path.GetDirectoryName(project.Replace('/', Path.DirectorySeparatorChar))!, "packages.lock.json");
            Assert.True(File.Exists(lockFile), $"{project} has no packages.lock.json");
            using var document = JsonDocument.Parse(File.ReadAllText(lockFile));
            foreach (var framework in document.RootElement.GetProperty("dependencies").EnumerateObject())
            {
                foreach (var package in framework.Value.EnumerateObject())
                {
                    if (package.Value.GetProperty("type").GetString() == "Project") continue;
                    var version = package.Value.GetProperty("resolved").GetString()!;
                    if (shipped.TryGetValue(package.Name, out var other))
                        Assert.True(other == version, $"{package.Name} is resolved as {other} and as {version} in the published projects");
                    shipped[package.Name] = version;
                }
            }
        }
        return shipped;
    }

    [Fact]
    public void Every_pinned_package_is_listed_with_its_version()
    {
        var root = RepositoryRoot();
        var rows = Rows(root);
        var pinned = PinnedPackages(root).ToList();
        Assert.NotEmpty(pinned);
        foreach (var (package, version) in pinned)
        {
            Assert.True(rows.TryGetValue(package, out var row), $"{package} is in Directory.Packages.props but not in docs/third-party-licences.md");
            Assert.True(row!.Version == version, $"{package} is pinned at {version} but listed as {row.Version}");
        }
    }

    [Fact]
    public void Every_shipped_package_is_listed_with_its_version_and_a_licence_text_that_exists()
    {
        var root = RepositoryRoot();
        var rows = Rows(root);
        var shipped = ShippedPackages(root);
        Assert.Contains("MailKit", shipped.Keys);                      // the lock files were really read
        Assert.Contains("SQLitePCLRaw.lib.e_sqlite3", shipped.Keys);   // transitive packages included

        foreach (var (package, version) in shipped)
        {
            Assert.True(rows.TryGetValue(package, out var row), $"{package} {version} is shipped but not listed in docs/third-party-licences.md");
            Assert.True(row!.Version == version, $"{package} is shipped as {version} but listed as {row.Version}");
            var texts = Regex.Matches(row.Line, @"`([A-Za-z0-9.\-]+\.txt)`").Select(m => m.Groups[1].Value).ToList();
            Assert.True(texts.Count > 0, $"{package} is shipped but its row names no licence text");
            foreach (var text in texts)
            {
                var file = new FileInfo(Path.Combine(root, "docs", "third-party", text));
                Assert.True(file.Exists, $"{package}: docs/third-party/{text} does not exist");
                Assert.True(file.Length > 200, $"{package}: docs/third-party/{text} is not a licence text");
            }
        }
    }

    [Fact]
    public void A_row_that_says_shipped_is_a_package_the_published_projects_really_use_and_the_other_way_round()
    {
        var root = RepositoryRoot();
        var rows = Rows(root);
        var shipped = ShippedPackages(root);
        foreach (var (package, _) in PinnedPackages(root))
        {
            var cells = rows[package].Line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            var saysShipped = cells[3].StartsWith("Yes", StringComparison.Ordinal);
            Assert.True(saysShipped == shipped.ContainsKey(package),
                $"{package}: the list says shipped = {saysShipped}, the lock files of the published projects say {shipped.ContainsKey(package)}");
        }
    }
}

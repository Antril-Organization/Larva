using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Larva.Tests;

/// <summary>
/// One version number: the VERSION file at the root is its only copy. The projects read it (Directory.Build.props, here
/// and in Antril); the editor extension's package.json is text, so it is checked against it here.
/// </summary>
public sealed class VersionTests
{
    private static readonly string Version = File.ReadAllText(Path.Combine(Repository.Root, "VERSION")).Trim();

    /// <summary>The version without a pre-release suffix (a release writes 0.8.0-beta.4; the extension says 0.8.0).</summary>
    private static string Core => Version.Split('-')[0];

    [Fact]
    public void The_VERSION_file_is_a_version()
    {
        Assert.Matches(new Regex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$"), Version);
    }

    [Fact]
    public void No_project_writes_its_own_version()
    {
        var own = Directory.EnumerateFiles(Repository.Root, "*.csproj", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(p => Regex.IsMatch(File.ReadAllText(p), @"<(Version|VersionPrefix|AssemblyVersion|FileVersion)>"))
            .Select(p => Path.GetRelativePath(Repository.Root, p))
            .ToList();
        Assert.True(own.Count == 0, "these projects write a version of their own instead of reading VERSION: " + string.Join(", ", own));
    }

    [Fact]
    public void The_editor_extension_has_the_same_version()
    {
        string folder = Path.Combine(Repository.Root, "vscode-larva");
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "package.json")))!;
        Assert.Equal(Core, (string?)package["version"]);
        string lockFile = Path.Combine(folder, "package-lock.json");
        if (File.Exists(lockFile))
        {
            var locked = JsonNode.Parse(File.ReadAllText(lockFile))!;
            Assert.Equal(Core, (string?)locked["version"]);
            Assert.Equal(Core, (string?)locked["packages"]?[""]?["version"]);
        }
    }

    [Fact]
    public void The_built_larva_says_the_version()
    {
        Assert.SkipUnless(File.Exists(Repository.LarvaCli), $"the CLI is not built ({Repository.LarvaCli})");
        string? product = FileVersionInfo.GetVersionInfo(Repository.LarvaCli).ProductVersion;
        Assert.Equal(Version, product?.Split('+')[0]);
    }
}

namespace Larva.Cli.Tests;

/// <summary>
/// A queen profile project: <c>larva new Queen-Profile</c> makes it (no language: a template of files), <c>larva build</c>
/// and <c>larva run</c> check its templates and its examples (nothing is compiled), and its files see its own profiles.
/// </summary>
public sealed class ProfileProjectTests
{
    [Fact]
    public void A_profile_project_is_made_and_checked()
    {
        string root = TestEnvironment.TempFolder("profile-project");
        var larva = new LarvaProcess { WorkingDirectory = root, Config = Path.Combine(root, "defaults.json"), UserLanguages = Path.Combine(root, "user-languages") };

        var (newCode, newText) = larva.Run("new", "Queen-Profile", "My_Shop");
        string shop = Path.Combine(root, "My_Shop");
        Assert.True(newCode == 0, newText);
        Assert.True(File.Exists(Path.Combine(shop, "project.queen")) && File.Exists(Path.Combine(shop, "profiles", "my-shop", "template.tqueen"))
            && File.Exists(Path.Combine(shop, "examples", "my-shop.queen")), "the project, its profile (named in lower case) and its example: " + newText);
        Assert.Contains("type: profile", File.ReadAllText(Path.Combine(shop, "project.queen")));
        Assert.Contains("profile my-shop:", File.ReadAllText(Path.Combine(shop, "profiles", "my-shop", "template.tqueen")));

        var build = new LarvaProcess { WorkingDirectory = shop, Config = larva.Config, UserLanguages = larva.UserLanguages };
        var (buildCode, buildText) = build.Run("build");
        Assert.True(buildCode == 0 && buildText.Contains("1 profile(s) and 1 queen file(s) checked"), buildText);
        var (runCode, runText) = build.Run("run");
        Assert.True(runCode == 0 && runText.Contains("checked"), runText);
        var (readCode, readText) = build.Run("queen", "read", Path.Combine("examples", "my-shop.queen"));
        Assert.True(readCode == 0 && readText.Contains("\"profile\": \"my-shop\""), "a file of the project sees the project's own profile: " + readText);

        // An example that breaks the profile, then a template with a problem of its own: errors, exit 1.
        File.WriteAllText(Path.Combine(shop, "examples", "my-shop.queen"), "queen 1.0;\nchunk SETTINGS:\n   workers: 99\n");
        (buildCode, buildText) = build.Run("build");
        Assert.True(buildCode == 1 && buildText.Contains("QN124"), buildText);
        File.WriteAllText(Path.Combine(shop, "examples", "my-shop.queen"), "queen 1.0;\nchunk SETTINGS:\n   workers: 2\n");
        File.WriteAllText(Path.Combine(shop, "profiles", "my-shop", "template.tqueen"), "tqueen 1.0;\nprofile my-shop: \"x\"\nchunk SETTINGS:\n   workers: COLOR\n");
        (buildCode, buildText) = build.Run("build");
        Assert.True(buildCode == 1 && buildText.Contains("TQ024"), buildText);
    }
}

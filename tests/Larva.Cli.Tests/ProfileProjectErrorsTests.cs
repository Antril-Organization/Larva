namespace Larva.Cli.Tests;

/// <summary>
/// A queen profile project that is not yet one (no profile, a profile with the name of larva's own, a queen file of
/// no profile), a new file of a profile that leaves something to fill in, and <c>larva hive</c> over projects that
/// depend on each other.
/// </summary>
public sealed class ProfileProjectErrorsTests
{
    private const string ShopTemplate = "tqueen 1.0;\nprofile shop: \"A shop\"\nchunk SHOP required:\n   owner: TEXT  required\n   size: INT(1..10) = 3\n";

    [Fact]
    public void A_profile_project_without_profiles_or_with_larva_s_own_names_is_an_error()
    {
        var bench = new Bench("profile-errors");
        string folder = bench.Folder("shop", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: Shop,\n   type: profile\n"));
        var larva = bench.In("shop");

        var (code, output) = larva.Run("build");
        Assert.Equal(1, code);
        Assert.Contains($"{Path.Combine(folder, "project.queen")}(1,1): error QN150: a profile project has its profiles in `profiles/<name>/template.tqueen`: there is none", output);
        Assert.Contains("Shop: 0 profile(s) and 0 queen file(s) checked (larva build: a profile project compiles nothing), 1 error(s)", output);

        bench.Folder("shop", (Path.Combine("profiles", "project", "template.tqueen"), "tqueen 1.0;\nprofile project: \"mine\"\nchunk X:\n   a: INT\n"),
            (Path.Combine("profiles", "shop", "template.tqueen"), ShopTemplate),
            (Path.Combine("examples", "shop.queen"), "queen 1.0;\nchunk SHOP:\n   owner: \"Ana\"\n"),
            (Path.Combine("examples", "unknown.queen"), "queen 1.0;\nchunk SHOP:\n   size: 2\n"));
        (code, output) = larva.Run("build");
        Assert.Equal(1, code);
        Assert.Contains($"{Path.Combine(folder, "profiles", "project", "template.tqueen")}(1,1): error QN151: `project` is larva's own profile: a project cannot make one of that name", output);
        Assert.Contains($"{Path.Combine(folder, "examples", "unknown.queen")}(1,1): error QN140: no profile is named `unknown` (the project's: project, shop)", output);
        Assert.Contains("Shop: 2 profile(s) and 2 queen file(s) checked (larva build: a profile project compiles nothing), 2 error(s)", output);
        // `larva run` checks the same, and runs nothing.
        (code, output) = larva.Run("run");
        Assert.Equal(1, code);
        Assert.Contains("error QN151", output);
        Assert.Contains("(larva run: ", output);
    }

    /// <summary>A new file of a profile has its defaults written, and says what is left to fill in (a required key with no default).</summary>
    [Fact]
    public void A_new_queen_file_says_what_is_left_to_fill_in()
    {
        var bench = new Bench("queen-new");
        bench.Folder(".git");
        bench.Folder(Path.Combine(".larva", "profiles", "shop"), ("template.tqueen", ShopTemplate));
        string folder = bench.Folder("here");
        var larva = bench.In("here");

        string output = larva.Ok("queen", "new", "shop");
        string file = Path.Combine(folder, "shop.queen");
        Assert.Contains($"{file}: a `shop` file", output);
        Assert.Contains("  to fill in (", output);
        Assert.Contains("): SHOP needs a `owner` (text)", output);
        string written = File.ReadAllText(file);
        Assert.Contains("chunk SHOP:\n   size: 3\n", written.ReplaceLineEndings("\n"));
        Assert.Contains("// owner: <text> (required)", written);

        // The name chooses the profile: a file of another name would not be a `shop` file.
        var (code, refused) = larva.Run("queen", "new", "shop", "mine.queen");
        Assert.Equal(1, code);
        Assert.Contains("error QN140: a `shop` file is named `shop.queen` (a file's name chooses its profile), not `mine.queen`", refused);
        Assert.False(File.Exists(Path.Combine(folder, "mine.queen")));
    }
}

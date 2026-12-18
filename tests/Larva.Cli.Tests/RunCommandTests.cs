namespace Larva.Cli.Tests;

/// <summary><c>larva run</c>: when the project is built again.</summary>
public sealed class RunCommandTests
{
    /// <summary>What a program built to try it is built with: the x64 back end makes Windows code only.</summary>
    private static string Fast => OperatingSystem.IsWindows() ? "x64 back end" : "O0";

    [Fact]
    public void Run_builds_again_when_the_effective_settings_change()
    {
        var world = ProjectWorld.Shared;
        // No BUILD chunk: every setting comes from `larva config`.
        string queen = world.Project("runner", "queen 1.0;\n\nchunk PROJ:\n   name: runner,\n   type: exe\n", ("Program.ant", ProjectWorld.Program()));
        var larva = world.In(Path.GetDirectoryName(queen)!);
        try
        {
            string first = larva.Ok("run");
            Assert.Contains(Fast, first);
            Assert.Contains("hello", first);
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(queen)!, "bin", "runner" + (OperatingSystem.IsWindows() ? ".exe" : "") + ".build")), "the build's stamp is next to the output");

            // Nothing changed: not built again.
            string again = larva.Ok("run");
            Assert.DoesNotContain("back end", again);
            Assert.Contains("hello", again);

            // A machine default the project does not set changed: built again, with it.
            larva.Ok("config", "optimization", "0");
            string changed = larva.Ok("run");
            Assert.Contains("O0", changed);
            Assert.Contains("hello", changed);

            // Back to the built-in value: built again too; then stable.
            larva.Ok("config", "--unset", "optimization");
            Assert.Contains(Fast, larva.Ok("run"));
            Assert.DoesNotContain("back end", larva.Ok("run"));
        }
        finally
        {
            larva.Run("config", "--unset", "optimization");
        }
    }

    /// <summary>
    /// Build options on the command line build every time, but they do not go into the stamp: a plain run after
    /// <c>larva run --backend x64</c> runs the program as built (it used to build again, the stamp naming the options).
    /// </summary>
    [Fact]
    public void Run_with_nothing_changed_does_not_build_again_after_a_run_with_options()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("optioned", "queen 1.0;\n\nchunk PROJ:\n   name: optioned,\n   type: exe\n", ("Program.ant", ProjectWorld.Program()));
        var larva = world.In(Path.GetDirectoryName(queen)!);
        string stamp = Path.Combine(Path.GetDirectoryName(queen)!, "bin", "optioned" + (OperatingSystem.IsWindows() ? ".exe" : "") + ".build");

        string[] options = OperatingSystem.IsWindows() ? ["--backend", "x64"] : ["-O1"];
        string shown = OperatingSystem.IsWindows() ? "x64 back end" : "O1";
        string withOptions = larva.Ok(["run", .. options]);
        Assert.Contains(shown, withOptions);
        Assert.Contains("hello", withOptions);
        Assert.DoesNotContain(options[0], File.ReadAllText(stamp));

        // Nothing changed: the program as built runs, nothing is built (plain run twice too).
        string plain = larva.Ok("run");
        Assert.DoesNotContain("back end", plain);
        Assert.Contains("hello", plain);
        Assert.DoesNotContain("back end", larva.Ok("run"));

        // Options given always build.
        Assert.Contains(shown, larva.Ok(["run", .. options]));
    }

    /// <summary>What a program writes beside its sources changes nothing; a resource taken away does.</summary>
    [Fact]
    public void Run_builds_again_when_a_resource_is_gone_and_not_for_other_files()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("embeds", "queen 1.0;\n\nchunk PROJ:\n   name: embeds,\n   type: exe\n\nchunk RESOURCES:\n   embed: *.txt\n",
            ("Program.ant", ProjectWorld.Program()), ("a.txt", "a"), ("b.txt", "b"));
        string folder = Path.GetDirectoryName(queen)!;
        var larva = world.In(folder);
        Assert.Contains("back end", larva.Ok("run"));
        File.WriteAllText(Path.Combine(folder, "written.log"), "by the program");
        Assert.DoesNotContain("back end", larva.Ok("run"));
        File.Delete(Path.Combine(folder, "b.txt"));
        Assert.Contains("back end", larva.Ok("run"));
        Assert.DoesNotContain("back end", larva.Ok("run"));
    }
}

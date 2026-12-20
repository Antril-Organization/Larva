namespace Larva.Cli.Tests;

/// <summary><c>larva hive</c> over projects: packing with the project's settings, adding and installing packages.</summary>
public sealed class HiveCommandTests
{
    private const string UnsafeLibrary = "into namespace Raw { public unsafe Peek(i32 v) : i32 { i32* p = &v; return *p; } }\n";

    [Fact]
    public void Pack_compiles_with_the_project_s_BUILD_settings()
    {
        var world = ProjectWorld.Shared;
        // The machine denies unsafe code; the project allows it (its BUILD chunk wins, as in `larva build`).
        string queen = world.Project("packed", "queen 1.0;\n\nchunk PROJ:\n   name: Raw,\n   type: library,\n   version: v1.0,\n   author: Me\n\nchunk BUILD:\n   unsafe: allow\n", ("raw.ant", UnsafeLibrary));
        var larva = world.In(Path.GetDirectoryName(queen)!);
        try
        {
            larva.Ok("config", "unsafe", "deny");
            string output = larva.Ok("hive", "pack");
            Assert.Contains("packed", output);
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(queen)!, "bin", "Raw-1.0.hive")));
        }
        finally
        {
            larva.Run("config", "--unset", "unsafe");
        }
    }

    /// <summary>A folder registry of the world with `Me/Raw 1.0` (a source package) published into it; the registry's folder.</summary>
    private static string Registry(ProjectWorld world)
    {
        string registry = Path.Combine(world.World.Root, "registry-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(registry);
        string library = world.Project("raw", "queen 1.0;\n\nchunk PROJ:\n   name: Raw,\n   type: library,\n   version: v1.0,\n   author: Me\n\nchunk HIVE:\n   publish: source\n",
            ("raw.ant", "into namespace Raw { public Peek(i32 v) : i32 { return v; } }\n"));
        Assert.Contains("published Me/Raw 1.0", world.In(Path.GetDirectoryName(library)!).Ok("hive", "publish", "--provider", "file:" + registry));
        return registry;
    }

    /// <summary>A project's HIVE chunk: the registry given, hashes only (nothing is signed); the cache is the world's (HIVE_CACHE).</summary>
    private static string Hive(string registry) =>
        $"chunk HIVE:\n   provider: file:{registry.Replace('\\', '/')},\n   verify: hashes\n";

    [Fact]
    public void Add_installs_first_and_keeps_the_file_s_line_endings()
    {
        var world = ProjectWorld.Shared;
        string registry = Registry(world);
        // LF line endings, a final newline.
        string text = "queen 1.0;\n\nchunk PROJ:\n   name: adder,\n   type: exe\n\n" + Hive(registry);
        string queen = world.Project("adder", text, ("Program.ant", ProjectWorld.Program()));
        var larva = world.In(Path.GetDirectoryName(queen)!);

        // A package the registry does not have: nothing is installed and the project is left as it was.
        Assert.Contains("Me/Nope", larva.Fails("hive", "add", "Me/Nope"));
        Assert.Equal(text, File.ReadAllText(queen));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(queen)!, "hive.lock")));

        string output = larva.Ok("hive", "add", "Me/Raw");
        Assert.Contains("installed 1 package", output);
        Assert.Contains("added `package: Me/Raw`", output);
        string written = File.ReadAllText(queen);
        Assert.DoesNotContain("\r", written);
        Assert.EndsWith("chunk DEPS:\n   package: Me/Raw\n", written);
        Assert.StartsWith(text, written);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(queen)!, "hive.lock")));
        // The project builds with it.
        Assert.Contains("no errors", larva.Ok("build", "--check"));

        // CRLF line endings and no final newline are kept too.
        string crlf = ("queen 1.0;\n\nchunk PROJ:\n   name: crlf,\n   type: exe\n\n" + Hive(registry) + "\nchunk DEPS:\n   package: Me/Raw").Replace("\n", "\r\n");
        string second = world.Project("crlf", crlf, ("Program.ant", ProjectWorld.Program()));
        world.In(Path.GetDirectoryName(second)!).Ok("hive", "add", "Me/Raw@1.0");
        string rewritten = File.ReadAllText(second);
        Assert.DoesNotContain("\r\n\r\n\r\n", rewritten);
        Assert.EndsWith("chunk DEPS:\r\n   package: Me/Raw@1.0", rewritten);
        Assert.DoesNotContain("\n", rewritten.Replace("\r\n", ""));
    }

    [Fact]
    public void Packages_are_searched_updated_withdrawn_and_removed()
    {
        var world = ProjectWorld.Shared;
        string registry = Registry(world);
        void Publish(string version) => world.In(Path.GetDirectoryName(world.Project("raw", $"queen 1.0;\n\nchunk PROJ:\n   name: Raw,\n   type: library,\n   version: v{version},\n   author: Me,\n   description: \"Peeks at numbers\"\n\nchunk HIVE:\n   publish: source\n",
            ("raw.ant", "into namespace Raw { public Peek(i32 v) : i32 { return v; } }\n")))!).Ok("hive", "publish", "--provider", "file:" + registry);
        string text = "queen 1.0;\n\nchunk PROJ:\n   name: updater,\n   type: exe\n\n" + Hive(registry);
        string queen = world.Project("updater", text, ("Program.ant", ProjectWorld.Program()));
        var larva = world.In(Path.GetDirectoryName(queen)!);
        larva.Ok("hive", "add", "Me/Raw@^1.0");

        // An update takes the newest that fits: never a pre-release nobody asked for, nor a withdrawn version.
        Assert.Contains("every package is at the newest version that fits", larva.Ok("hive", "update"));
        Publish("1.1");
        Publish("1.2.0-rc.1");
        Publish("1.3");
        Assert.Contains("withdrew Me/Raw 1.3", larva.Ok("hive", "yank", "Me/Raw@1.3"));
        Assert.Contains("Me/Raw 1.0", larva.Ok("hive", "install"));
        Assert.Contains("Me/Other is not installed in this project", larva.Fails("hive", "update", "Me/Other"));
        Assert.Contains("Me/Raw 1.0 -> 1.1", larva.Ok("hive", "update", "Me/Raw"));
        Assert.Contains("Me/Raw 1.3 is offered again", larva.Ok("hive", "unyank", "Me/Raw@1.3"));
        Assert.Contains("Me/Raw 1.1 -> 1.3", larva.Ok("hive", "update"));
        Assert.Contains("no errors", larva.Ok("build", "--check"));

        string found = larva.Ok("hive", "search", "peeks", "raw");
        Assert.Matches(@"Me/Raw 1\.3 +Peeks at numbers", found);
        Assert.Contains("1 in ", found);
        Assert.Contains("0 in ", larva.Fails("hive", "search", "nothing-like-it"));

        // The pre-release, asked for; then no package at all.
        Assert.Contains("Me/Raw 1.2.0-rc.1", larva.Ok("hive", "add", "Me/Raw@1.2.0-rc.1"));
        Assert.Contains("no errors", larva.Ok("build", "--check"));
        Assert.Contains("removed `package: Me/Raw`", larva.Ok("hive", "remove", "Me/Raw"));
        Assert.Equal(text.TrimEnd(), File.ReadAllText(queen).TrimEnd());
        Assert.Contains("has no `package: Me/Raw` in DEPS", larva.Fails("hive", "remove", "Me/Raw"));
    }

    [Fact]
    public void Install_installs_the_packages_of_proj_dependencies()
    {
        var world = ProjectWorld.Shared;
        string registry = Registry(world);
        // lib needs Me/Raw; app needs lib (and no package itself); app's install must bring Me/Raw.
        string library = world.Project("lib", "queen 1.0;\n\nchunk PROJ:\n   name: lib,\n   type: library\n\nchunk DEPS:\n   package: Me/Raw\n",
            ("Lib.ant", "import Raw;\ninto namespace Lib { public Twice(i32 v) : i32 { return Peek(v) * 2; } }\n"));
        string relative = Path.GetRelativePath(world.World.Root, Path.GetDirectoryName(library)!).Replace('\\', '/');
        string app = world.Project("app", $"queen 1.0;\n\nchunk PROJ:\n   name: app,\n   type: exe\n\n{Hive(registry)}\nchunk DEPS:\n   proj: ../{relative}\n",
            ("Program.ant", "import System;\nimport Lib;\ninto namespace App { Main() { Console.WriteLine(Twice(21)); } }\n"));
        var larva = world.In(Path.GetDirectoryName(app)!);
        string output = larva.Ok("hive", "install");
        Assert.Contains("Me/Raw 1.0", output);
        Assert.Contains("installed 1 package", output);
        Assert.Contains("\"Me/Raw\"", File.ReadAllText(Path.Combine(Path.GetDirectoryName(app)!, "hive.lock")));
        Assert.Contains("no errors", larva.Ok("build", "--check"));
    }
}

namespace Larva.Cli.Tests;

/// <summary>
/// Commands stopped by what is on disk rather than by what they were told: a file where a new project's folder would
/// go, a settings file that cannot be written, a queen file another program holds, a project that does not compile
/// when it is run. And <c>larva hive add</c> writing a project's DEPS chunk, with projects that depend on each other.
/// </summary>
public sealed class CommandFailuresTests
{
    [Fact]
    public void New_does_not_make_a_project_where_a_file_is_in_the_way()
    {
        var bench = new Bench("new-in-the-way");
        string folder = bench.Folder("here", ("My_Shop", "a file"), ("Thing", "a file"));
        var larva = bench.In("here");
        foreach (var (template, name) in new[] { ("Queen-Profile", "My_Shop"), ("Console-App", "Thing") })
        {
            var (code, output) = larva.Run("new", template, name);
            Assert.True(code == 1, $"larva new {template} {name} exited {code}: {output}");
            Assert.StartsWith("larva new: ", output);
            Assert.Contains(Path.Combine(folder, name), output);
            Assert.Single(output.Trim().ReplaceLineEndings("\n").Split('\n'));
            Assert.Equal("a file", File.ReadAllText(Path.Combine(folder, name)));
        }
    }

    [Fact]
    public void New_lists_no_language_when_none_is_installed()
    {
        var world = new LanguageWorld("new-no-language");
        string listed = world.Larva.Ok("new").ReplaceLineEndings("\n");
        Assert.Contains("Templates (larva new <template> [Name] [--lang <language>]):\n", listed);
        Assert.EndsWith("Languages (--lang):\n  none installed\n", listed);
    }

    [Fact]
    public void Polyglot_names_needs_a_core_library_for_a_library_that_is_not_it()
    {
        var bench = new Bench("polyglot-core");
        bench.Folder("here", ("lib.ant", "into namespace Lib { public class Box { public static Get() : i32 { return 1; } } }\n"));
        var larva = bench.In("here");
        larva.Ok("lib", "-o", "Lib.dll", "lib.ant");
        var (code, output) = larva.Run("polyglot", "names", "Lib.dll", "--core", "nowhere");
        Assert.Equal(1, code);
        Assert.Equal("larva: System.Core not found (System.Core.dll next to larva, --core <library or folder>, or LARVA_CORE)", output.Trim());
    }

    /// <summary>A settings file that cannot be written (its folder's name is a file's) is said in one line; nothing is set.</summary>
    [Fact]
    public void Config_says_when_the_settings_file_cannot_be_written()
    {
        string root = TestEnvironment.TempFolder("config-unwritable");
        string blocker = Path.Combine(root, "settings");
        File.WriteAllText(blocker, "a file where the settings' folder would be");
        var larva = new LarvaProcess { WorkingDirectory = root, Config = Path.Combine(blocker, "defaults.json"), UserLanguages = Path.Combine(root, "user-languages") };
        foreach (string[] arguments in new string[][] { ["config", "optimization", "2"], ["config", "--unset", "optimization"] })
        {
            var (code, output) = larva.Run(arguments);
            Assert.True(code == 1, $"larva {string.Join(" ", arguments)} exited {code}: {output}");
            Assert.StartsWith("larva: ", output);
            Assert.DoesNotContain("optimization: ", output);
            Assert.DoesNotContain("   at ", output);
        }
        Assert.Equal("a file where the settings' folder would be", File.ReadAllText(blocker));
    }

    [Fact]
    public void Queen_read_says_when_the_file_cannot_be_read()
    {
        var bench = new Bench("queen-held");
        string folder = bench.Folder("here", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: Held\n"));
        var larva = bench.In("here");
        Assert.Contains("\"profile\": \"project\"", larva.Ok("queen", "read", "project.queen"));
        using (new FileStream(Path.Combine(folder, "project.queen"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (code, output) = larva.Run("queen", "read", "project.queen");
            Assert.Equal(1, code);
            Assert.Contains("\"code\": \"QN101\"", output);
            Assert.Contains("cannot read it: ", output);
            (code, output) = larva.Run("queen", "pack", "project.queen");
            Assert.Equal(1, code);
            Assert.Contains("error QN101: cannot read it: ", output);
        }
        Assert.False(File.Exists(Path.Combine(folder, "project.qbin")));
    }

    [Fact]
    public void Run_of_a_project_that_does_not_compile_shows_its_errors_and_runs_nothing()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("broken-run", "queen 1.0;\n\nchunk PROJ:\n   name: Broken\n", ("Program.ant", "Main() {\n"));
        string folder = Path.GetDirectoryName(queen)!;
        var (code, output) = world.In(folder).Run("run");
        Assert.Equal(1, code);
        Assert.Contains($"{Path.Combine(folder, "Program.ant")}(2,1): error AN0010: expected '}}', found end of file", output);
        Assert.False(File.Exists(Path.Combine(folder, "bin", "Broken.exe")));
    }

    // ── larva hive ─────────────────────────────────

    private const string Raw = "into namespace Raw { public class Box { public static Peek(i32 v) : i32 { return v; } } }\n";

    private static string Library(string name) =>
        $"queen 1.0;\n\nchunk PROJ:\n   name: {name},\n   type: library,\n   version: v1.2,\n   author: Me\n\nchunk HIVE:\n   provider: ../registry\n";

    /// <summary>A bench whose <c>registry</c> folder has the packages <c>Me/Raw</c> and <c>Me/Upper</c> 1.2.</summary>
    private static Bench Packages()
    {
        var bench = new Bench("hive-deps");
        bench.Folder("registry");
        bench.Folder("raw", ("project.queen", Library("Raw")), ("raw.ant", Raw));
        bench.In("raw").Ok("hive", "publish");
        bench.Folder("upper", ("project.queen", Library("Upper")), ("upper.ant", "into namespace Upper { public class Case { public static Twice(i32 v) : i32 { return v * 2; } } }\n"));
        bench.In("upper").Ok("hive", "publish");
        return bench;
    }

    /// <summary>The first package of a project makes its DEPS chunk (after one blank line, whatever the file ended with); the next goes after it, with the comma between them.</summary>
    [Fact]
    public void Add_writes_the_DEPS_chunk_and_then_its_next_entry()
    {
        var bench = Packages();
        const string text = "queen 1.0;\n\nchunk PROJ:\n   name: app,\n   type: exe\n\nchunk HIVE:\n   provider: ../registry,\n   verify: hashes\n";
        string queen = Path.Combine(bench.Folder("app", ("project.queen", text + "\n\n\n")), "project.queen");
        var app = bench.In("app");
        Assert.Contains("added `package: Me/Raw` to project.queen", app.Ok("hive", "add", "Me/Raw"));
        Assert.Equal(text + "\nchunk DEPS:\n   package: Me/Raw\n", File.ReadAllText(queen));
        Assert.Contains("added `package: Me/Upper@1.2` to project.queen", app.Ok("hive", "add", "Me/Upper@1.2"));
        Assert.Equal(text + "\nchunk DEPS:\n   package: Me/Raw,\n   package: Me/Upper@1.2\n", File.ReadAllText(queen));

        // A package the registry does not have, or a name that is not a package's: the file stays as it is.
        string before = File.ReadAllText(queen);
        var (code, output) = app.Run("hive", "add", "Me/Nothing");
        Assert.Equal(1, code);
        Assert.Contains("Me/Nothing", output);
        (code, output) = app.Run("hive", "add", "not a package");
        Assert.Equal(1, code);
        Assert.Contains("larva hive add Author/Name[@version]", output);
        Assert.Equal(before, File.ReadAllText(queen));
    }

    /// <summary>The packages of every project a project depends on are installed with it, each once, however the projects reach each other.</summary>
    [Fact]
    public void Install_brings_the_packages_of_dependencies_of_dependencies_once()
    {
        var bench = Packages();
        static string Project(string name, string deps) => $"queen 1.0;\n\nchunk PROJ:\n   name: {name},\n   type: library\n\nchunk DEPS:\n{deps}\n";
        bench.Folder("deep", ("project.queen", Project("Deep", "   package: Me/Raw")),
            ("deep.ant", "import Raw;\ninto namespace Deep { public class D { public static One() : i32 { return Box.Peek(1); } } }\n"));
        bench.Folder("left", ("project.queen", Project("Left", "   proj: ../deep,\n   package: Me/Upper")),
            ("left.ant", "import Deep;\ninto namespace Left { public class L { public static One() : i32 { return D.One(); } } }\n"));
        bench.Folder("right", ("project.queen", Project("Right", "   proj: ../deep,\n   proj: ../left")),
            ("right.ant", "import Left;\ninto namespace Right { public class R { public static One() : i32 { return L.One(); } } }\n"));
        string app = bench.Folder("app", ("project.queen", "queen 1.0;\n\nchunk PROJ:\n   name: app,\n   type: exe\n\nchunk HIVE:\n   provider: ../registry,\n   verify: hashes\n\nchunk DEPS:\n   proj: ../left,\n   proj: ../right\n"),
            ("Program.ant", "import System;\nimport Right;\ninto namespace App { Main() { Console.WriteLine(R.One()); } }\n"));
        string output = bench.In("app").Ok("hive", "install");
        Assert.Contains("Me/Raw 1.2", output);
        Assert.Contains("Me/Upper 1.2", output);
        Assert.Contains("installed 2 package", output);
        string locked = File.ReadAllText(Path.Combine(app, "hive.lock"));
        Assert.Equal(2, locked.Split("\"Me/Raw\"").Length);
        Assert.Equal(2, locked.Split("\"Me/Upper\"").Length);
        Assert.Contains("no errors", bench.In("app").Ok("build", "--check"));
    }
}

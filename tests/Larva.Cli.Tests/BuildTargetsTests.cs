namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva build</c>, <c>larva lib</c> and <c>larva run</c> where the earlier tests stop: a System.Core named with
/// <c>--core</c> that is not one, the target a project sets (the web, another platform), a library for C asked of a
/// platform that has none, a Main that cannot read the command line, a dependency kept apart that does not compile,
/// and quoted functions whose translator is not there.
/// </summary>
public sealed class BuildTargetsTests
{
    private const string Library = "into namespace Lib { public class Box { public static Get() : i32 { return 1; } } }\n";

    private static (string Folder, LarvaProcess Larva) Sources(params (string File, string Text)[] more)
    {
        var bench = new Bench("build-targets");
        string folder = bench.Folder("here", [("Program.ant", ProjectWorld.Program()), ("lib.ant", Library), .. more]);
        return (folder, bench.In("here"));
    }

    [Fact]
    public void Lib_of_libraries_alone_has_nothing_to_compile()
    {
        var (folder, larva) = Sources();
        var (code, output) = larva.Run("lib", "-o", "Both.dll", "One.lva");
        Assert.Equal(2, code);
        Assert.Equal("larva lib: no source file to compile", output.Trim());
        Assert.False(File.Exists(Path.Combine(folder, "Both.dll")));
    }

    [Fact]
    public void A_core_library_that_is_not_one_is_said_before_anything_is_compiled()
    {
        var (folder, larva) = Sources(("Junk.dll", "junk"), ("Old.lva", "LVA\u007frest of an older library"));
        foreach (var (core, why) in new[] { ("Junk.dll", "not a Larva HIR assembly (.lva)"), ("Old.lva", "format version 127; this Larva reads versions ") })
        {
            foreach (string[] command in new string[][] { ["build", "--check", "--core", core, "Program.ant"], ["lib", "-o", "L.dll", "--core", core, "lib.ant"], ["types", "--core", core, "Program.ant"] })
            {
                var (code, output) = larva.Run(command);
                Assert.True(code == 1, $"larva {string.Join(" ", command)} exited {code}: {output}");
                Assert.StartsWith($"larva: {core} is not a System.Core this larva reads ({why}", output);
                Assert.EndsWith("); reinstall Larva", output.Trim());
            }
        }
        Assert.False(File.Exists(Path.Combine(folder, "L.dll")));

        // A library another program holds cannot be read: said with its name, in one line.
        using (new FileStream(Path.Combine(folder, "Junk.dll"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (code, output) = larva.Run("build", "--check", "--core", "Junk.dll", "Program.ant");
            Assert.Equal(1, code);
            Assert.StartsWith("larva: Junk.dll: ", output);
            Assert.Single(output.Trim().ReplaceLineEndings("\n").Split('\n'));
        }
    }

    /// <summary>A folder of sources as System.Core (working on the library itself): their errors are the build's.</summary>
    [Fact]
    public void A_core_folder_whose_sources_do_not_compile_shows_their_errors()
    {
        var (folder, larva) = Sources((Path.Combine("core", "Core.ant"), "into namespace System { public class Broken { \n"));
        var (code, output) = larva.Run("build", "--check", "--core", "core", "Program.ant");
        Assert.Equal(1, code);
        Assert.Contains($"{Path.Combine(folder, "core", "Core.ant")}(2,1): error AN0010: expected `}}`, found end of file", output);
        Assert.DoesNotContain("no errors", output);
    }

    [Fact]
    public void A_core_folder_s_errors_are_said_once()
    {
        var (_, larva) = Sources((Path.Combine("core", "Core.ant"), "into namespace System { public class Broken { \n"));
        var (_, output) = larva.Run("build", "--check", "--core", "core", "Program.ant");
        // The error, and under it the place it is also about: the `{` that is not closed.
        var lines = output.Trim().ReplaceLineEndings("\n").Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Contains("Core.ant(2,1): error AN0010: ", lines[0]);
        Assert.StartsWith("  ", lines[1]);
        Assert.EndsWith("Core.ant(1,45): note: this `{` is not closed", lines[1]);
    }

    [Fact]
    public void A_library_for_C_is_checked_like_a_program_and_nothing_is_written()
    {
        if (!OperatingSystem.IsWindows())
            return; // a library for C is built for Windows only yet
        var (folder, larva) = Sources();
        string output = larva.Ok("build", "--check", "--dll", "--timings", "lib.ant");
        Assert.Contains("no errors (1 file; System.Core (", output);
        Assert.False(File.Exists(Path.Combine(folder, "lib.dll")));
        Assert.False(File.Exists(Path.Combine(folder, "lib.exe")));
    }

    /// <summary>A library for C is a Windows DLL for now: asked for another platform, nothing is built.</summary>
    [Fact]
    public void A_library_for_C_is_not_built_for_linux_or_macos()
    {
        var (folder, larva) = Sources();
        foreach (string platform in new[] { "linux-x64", "macos-arm64" })
        {
            var (code, output) = larva.Run("build", "--dll", "--target", platform, "--backend", "llvm", "-o", "out/lib.so", "lib.ant");
            Assert.Equal(2, code);
            Assert.Equal($"larva: a library for C is built for Windows only yet; {platform} builds programs", output.Trim());
        }
        Assert.False(Directory.Exists(Path.Combine(folder, "out")));
    }

    /// <summary>A Main with one parameter reads the command line as an array of text; an array of anything else is no program.</summary>
    [Fact]
    public void A_Main_that_takes_an_array_of_numbers_is_refused()
    {
        if (!OperatingSystem.IsWindows())
            return; // the x64 back end writes Windows objects
        var (folder, larva) = Sources(("Numbers.ant", "import System;\nMain(i32[] numbers) : i32 { return 0; }\n"));
        var (code, output) = larva.Run("build", "--backend", "x64", "-o", "numbers.exe", "Numbers.ant");
        Assert.Equal(1, code);
        Assert.Contains("Main: a program's command line is an array of text (System.Core's Environment.GetCommandLineArgs)", output);
        Assert.StartsWith("larva: ", output);
        Assert.False(File.Exists(Path.Combine(folder, "numbers.exe")));
    }

    /// <summary>What a project's BUILD says applies when the command line does not: `target: wasm` builds for the web, and `larva run` runs it with Node.</summary>
    [Fact]
    public void A_project_for_the_web_is_built_and_run_as_its_BUILD_says()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("web", "queen 1.0;\n\nchunk PROJ:\n   name: Web\n\nchunk BUILD:\n   backend: x64,\n   target: wasm\n", ("Program.ant", ProjectWorld.Program()));
        string folder = Path.GetDirectoryName(queen)!;
        var larva = world.In(folder);
        string output = larva.Ok("build");
        Assert.Contains("Web.wasm, Web.js, Web.html (", output);
        foreach (string file in new[] { "Web.wasm", "Web.js", "Web.html" })
            Assert.True(new FileInfo(Path.Combine(folder, "bin", file)).Length > 0, file);
        Assert.False(File.Exists(Path.Combine(folder, "bin", "Web.exe")));

        // run: the program's runtime under Node; without Node, said in one line.
        bool node = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(d => d.Length > 0 && (File.Exists(Path.Combine(d, "node.exe")) || File.Exists(Path.Combine(d, "node"))));
        var (code, ran) = larva.Run("run");
        if (node)
        {
            Assert.True(code == 0, ran);
            Assert.Contains("hello", ran);
        }
        else
        {
            Assert.Equal(1, code);
            Assert.Contains("larva run: cannot start node: ", ran);
        }
    }

    /// <summary>A project for another platform is checked as any other; the direct back end only makes Windows code.</summary>
    [Fact]
    public void A_project_for_another_platform_is_checked_and_needs_LLVM_to_build()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("nix", "queen 1.0;\n\nchunk PROJ:\n   name: Nix\n\nchunk BUILD:\n   target: linux-x64\n", ("Program.ant", ProjectWorld.Program()));
        var larva = world.In(Path.GetDirectoryName(queen)!);
        Assert.Contains("no errors (1 file", larva.Ok("build", "--check"));
        var (code, output) = larva.Run("build", "--check", "--backend", "x64");
        Assert.Equal(2, code);
        Assert.Equal("larva: the x64 back end makes Windows code; linux-x64 is built with LLVM (--backend llvm)", output.Trim());
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(queen)!, "bin")));
    }

    private const string Motor = "into namespace Engine\n{\n\tpublic class Motor\n\t{\n\t\tpublic static Power() : i32 { return 7; }\n\t}\n}\n";
    private const string UsesMotor = "import System;\nimport Engine;\n\ninto namespace App\n{\n\tMain()\n\t{\n\t\tConsole.WriteLine(Motor.Power());\n\t}\n}\n";

    /// <summary>A dependency that manages memory another way is compiled on its own: its errors stop the build, at their place in its source.</summary>
    [Fact]
    public void A_dependency_kept_apart_that_does_not_compile_stops_the_build()
    {
        var bench = new Bench("build-foreign");
        string engine = bench.Folder("engine", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: Engine,\n   type: library\nchunk BUILD:\n   gc: manual\n"), ("Motor.ant", Motor));
        bench.Folder("app", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: App\nchunk DEPS:\n   proj: ../engine\n"), ("Program.ant", UsesMotor));
        var larva = bench.In("app");
        Assert.Contains("no errors", larva.Ok("build", "--check"));

        File.WriteAllText(Path.Combine(engine, "Motor.ant"), Motor.Replace("return 7;", "return 7"));
        var (code, output) = larva.Run("build", "--check");
        Assert.Equal(1, code);
        Assert.Contains($"{Path.Combine(engine, "Motor.ant")}(5,42): error AN0010: expected `;`, found `}}`", output);
        Assert.DoesNotContain("no errors", output);
    }

    [Fact]
    public void A_dependency_kept_apart_without_sources_is_named()
    {
        var bench = new Bench("build-foreign-empty");
        bench.Folder("empty", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: Empty,\n   type: library\nchunk BUILD:\n   gc: manual\n"));
        bench.Folder("app", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: App\nchunk DEPS:\n   proj: ../empty\n"), ("Program.ant", ProjectWorld.Program()));
        var (code, output) = bench.In("app").Run("build", "--check");
        Assert.Equal(1, code);
        Assert.Contains("Empty", output);
        Assert.NotEqual("larva:", output.Trim());
    }

    // ── Quoted functions ───────────────────────────

    private const string Quoting = """
        import System;
        import System.Collections;
        import System.Runtime.Quoting;

        public class Box { public: i32 Size; new(i32 Size); }

        public static class Tr
        {
            public:
                static Typed<T>(QuoteNode tree) : str => "G:" + nameof(T) + ":" + tree.ToString();
                static Boom(QuoteNode tree) : str { throw new Exception("boom"); }
        }

        public class Holder<T>
        {
            public:
                new() { }
                Take([CompileWith("Tr.Typed")] const func<T> : bool f) : str => f.Compiled ?? "none";
        }

        Lost([CompileWith("Nowhere.Go")] const func<Box> : bool f) : str => f.Compiled ?? "none";
        NoDot([CompileWith("Go")] const func<Box> : bool f) : str => f.Compiled ?? "none";
        Bang([CompileWith("Tr.Boom")] const func<Box> : bool f) : str => f.Compiled ?? "none";

        Later<T>() : str => new Holder<T>().Take((T x) => true);
        LaterList<T>() : str => new Holder<List<T>>().Take((List<T> x) => true);
        LaterArray<T>() : str => new Holder<T[]>().Take((T[] x) => true);

        """;

    private static string MainOf(params string[] lines) =>
        "import System;\n\nMain() : i32\n{\n" + string.Concat(lines.Select(l => "    " + l + "\n")) + "    return 0;\n}\n";

    /// <summary>A parameter that names a translator there is not is an error of the build, at each quoted function passed to it.</summary>
    [Fact]
    public void A_translator_that_is_not_there_is_an_error_at_the_quoted_function()
    {
        string main = MainOf("Console.WriteLine(Lost(b => b.Size > 1));", "Console.WriteLine(NoDot(b => b.Size > 2));");
        var (folder, larva) = Sources(("Quoting.ant", Quoting.ReplaceLineEndings("\n")), ("Main.ant", main));
        var (code, output) = larva.Run("build", "--check", "Quoting.ant", "Main.ant");
        Assert.Equal(1, code);
        Assert.Contains($"{Path.Combine(folder, "Main.ant")}(5,28): error: [CompileWith(\"Nowhere.Go\")]: no static function Nowhere.Go(QuoteNode tree) : str", output);
        Assert.Contains($"{Path.Combine(folder, "Main.ant")}(6,29): error: [CompileWith(\"Go\")]: no static function Go(QuoteNode tree) : str", output);
        Assert.DoesNotContain("no errors", output);
    }

    /// <summary>Inside generic code the translator's type argument is not known when the program is built: those are left, the others translated.</summary>
    [Fact]
    public void Quoted_functions_in_generic_code_do_not_stop_the_build()
    {
        if (!OperatingSystem.IsWindows())
            return; // the x64 back end writes Windows programs
        string main = MainOf("Console.WriteLine(Later<Box>());", "Console.WriteLine(LaterList<Box>());", "Console.WriteLine(LaterArray<Box>());", "Console.WriteLine(new Holder<Box>().Take(b => b.Size == 1));");
        var (folder, larva) = Sources(("Quoting.ant", Quoting.ReplaceLineEndings("\n")), ("Main.ant", main));
        string output = larva.Ok("build", "--backend", "x64", "-o", "quoted.exe", "Quoting.ant", "Main.ant");
        Assert.Contains("quoted.exe (x64 back end, entry ", output);
        using var program = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(folder, "quoted.exe")) { RedirectStandardOutput = true })!;
        string printed = program.StandardOutput.ReadToEnd().ReplaceLineEndings("\n");
        program.WaitForExit(30_000);
        Assert.Equal(0, program.ExitCode);
        Assert.EndsWith("G:Box:(b.Size == 1)\n", printed);
        Assert.Equal(4, printed.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void A_translator_that_throws_is_an_error_of_the_build_in_one_line()
    {
        string main = MainOf("Console.WriteLine(Bang(b => b.Size > 1));");
        var (_, larva) = Sources(("Quoting.ant", Quoting.ReplaceLineEndings("\n")), ("Main.ant", main));
        var (code, output) = larva.Run("build", "--check", "Quoting.ant", "Main.ant");
        Assert.Equal(1, code);
        Assert.Contains("error: [CompileWith(\"Tr.Boom\")]: the translator threw an exception", output);
    }
}

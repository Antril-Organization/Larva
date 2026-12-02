namespace Larva.Cli.Tests;

/// <summary>
/// What <c>larva build</c> and <c>larva lib</c> keep in larva's data folder (the test's own, <c>LARVA_DATA</c>): System.Core
/// compiled from a folder of sources (<c>--core</c>, or the working copy's) and cached, <c>--no-cache</c>, System.Data
/// compiled when a source names it, the caches found again by the next build, and the toolchain a native program needs.
/// </summary>
public sealed class BuildCachesTests : IDisposable
{
    private readonly IsolatedData data = new("build-caches-data");

    public void Dispose() => data.Dispose();

    /// <summary>The working copy's System.Core sources (what a larva without System.Core.dll beside it compiles).</summary>
    private static string CoreSources => Path.Combine(LarvaProcess.Repository, "Library", "System.Core");

    private static (string Folder, LarvaProcess Larva) Sources(params (string File, string Text)[] files)
    {
        var bench = new Bench("build-caches");
        string folder = bench.Folder("here", [("Program.ant", ProjectWorld.Program()), .. files]);
        return (folder, bench.In("here"));
    }

    /// <summary>The cache's System.Core files (<c>System.Core-&lt;key&gt;.lva</c>).</summary>
    private string[] CachedCores() => [.. data.Files("cache").Where(f => f.StartsWith("System.Core-", StringComparison.Ordinal) && f.EndsWith(".lva", StringComparison.Ordinal))];

    [Fact]
    public void A_core_folder_is_compiled_once_into_the_data_folder_and_found_there_by_the_next_build()
    {
        var (_, larva) = Sources();
        Assert.Empty(data.Files("cache"));
        string first = larva.Ok("build", "--check", "--timings", "--borrowcheck", "off", "--core", CoreSources, "Program.ant");
        Assert.Contains("no errors (1 file; System.Core (compiled now) ", first);
        string cached = Assert.Single(CachedCores());
        Assert.Matches("^System\\.Core-[0-9A-F]{16}\\.lva$", cached);
        Assert.Equal((byte)'L', File.ReadAllBytes(data.Of("cache", cached))[0]);

        // The next build reads it (the timings say so) and leaves it as it was.
        var written = File.GetLastWriteTimeUtc(data.Of("cache", cached));
        string second = larva.Ok("build", "--check", "--timings", "--borrowcheck", "off", "--core", CoreSources, "Program.ant");
        Assert.Contains("no errors (1 file; System.Core (compiled library) ", second);
        Assert.Equal([cached], CachedCores());
        Assert.Equal(written, File.GetLastWriteTimeUtc(data.Of("cache", cached)));

        // Without --core the working copy's sources are found above larva: the same sources, the same entry.
        Assert.Contains("System.Core (compiled library) ", larva.Ok("build", "--check", "--timings", "--borrowcheck", "off", "Program.ant"));
        Assert.Equal([cached], CachedCores());
    }

    [Fact]
    public void No_cache_compiles_System_Core_again_and_keeps_the_result()
    {
        var (_, larva) = Sources();
        larva.Ok("build", "--check", "--borrowcheck", "off", "--core", CoreSources, "Program.ant");
        string cached = Assert.Single(CachedCores());
        var written = File.GetLastWriteTimeUtc(data.Of("cache", cached));
        Thread.Sleep(50);

        string again = larva.Ok("build", "--check", "--timings", "--no-cache", "--borrowcheck", "off", "--core", CoreSources, "Program.ant");
        Assert.Contains("System.Core (compiled now) ", again);
        Assert.Equal([cached], CachedCores());
        Assert.True(File.GetLastWriteTimeUtc(data.Of("cache", cached)) > written, "the cache entry is written again");
    }

    /// <summary>A folder of sources of a System.Core of one's own: compiled, keyed by its text (a change is a new entry).</summary>
    [Fact]
    public void A_core_folder_of_other_sources_is_another_cache_entry()
    {
        var (folder, larva) = Sources();
        string core = Path.Combine(folder, "core");
        Directory.CreateDirectory(core);
        foreach (string file in Directory.GetFiles(CoreSources))
            File.Copy(file, Path.Combine(core, Path.GetFileName(file)));
        larva.Ok("build", "--check", "--borrowcheck", "off", "--core", core, "Program.ant");
        string first = Assert.Single(CachedCores());

        File.AppendAllText(Path.Combine(core, "Console.ant"), "\n// one more line\n");
        Assert.Contains("System.Core (compiled now) ", larva.Ok("build", "--check", "--timings", "--borrowcheck", "off", "--core", core, "Program.ant"));
        var both = CachedCores();
        Assert.Equal(2, both.Length);
        Assert.Contains(first, both);
    }

    private const string UsesData = "import System;\nimport System.Data;\n\ninto namespace App\n{\n\tMain()\n\t{\n\t\tConsole.WriteLine(ColumnType.Text == ColumnType.Text);\n\t}\n}\n";

    /// <summary>A source that names System.Data: the library is compiled from the working copy's sources and cached.</summary>
    [Fact]
    public void A_source_that_names_System_Data_gets_it_compiled_and_cached()
    {
        var (_, larva) = Sources(("Data.ant", UsesData));
        Assert.Contains("no errors", larva.Ok("build", "--check", "--borrowcheck", "off", "Data.ant"));
        string library = Assert.Single(data.Files("cache"), f => f.StartsWith("System.Data-", StringComparison.Ordinal));
        Assert.EndsWith(".lva", library);
        var written = File.GetLastWriteTimeUtc(data.Of("cache", library));

        // Found there by the next build, and by `larva lib`.
        Assert.Contains("no errors", larva.Ok("build", "--check", "--borrowcheck", "off", "Data.ant"));
        File.WriteAllText(Path.Combine(larva.WorkingDirectory, "Store.ant"), "import System.Data;\ninto namespace Store { public class Kinds { public static Text() : ColumnType { return ColumnType.Text; } } }\n");
        Assert.Contains("Store.dll: 1 types", larva.Ok("lib", "-o", "Store.dll", "Store.ant"));
        Assert.Equal(written, File.GetLastWriteTimeUtc(data.Of("cache", library)));
        Assert.Single(data.Files("cache"), f => f.StartsWith("System.Data-", StringComparison.Ordinal));
    }

    private const string Quoting = """
        import System;
        import System.Runtime.Quoting;

        public class Box { public: i32 Size; new(i32 Size); }

        public static class Tr
        {
            public:
                static Text(QuoteNode tree) : str => "T:" + tree.ToString();
                static Boom(QuoteNode tree) : str { throw new Exception("boom"); }
        }

        Take([CompileWith("Tr.Text")] const func<Box> : bool f) : str => f.Compiled ?? "none";
        Bang([CompileWith("Tr.Boom")] const func<Box> : bool f) : str => f.Compiled ?? "none";

        """;

    /// <summary>
    /// A quoted function's translation (and a translator's error: the same tree gives the same one) is kept in the data
    /// folder's <c>cache/quotes</c>, one file each, and the next build takes it from there instead of running the translators.
    /// </summary>
    [Fact]
    public void Translations_of_quoted_functions_are_kept_for_the_next_build()
    {
        string main = "import System;\n\nMain() : i32\n{\n    Console.WriteLine(Take(b => b.Size > 1));\n    return 0;\n}\n";
        var (folder, larva) = Sources(("Quoting.ant", Quoting.ReplaceLineEndings("\n")), ("Main.ant", main));
        string first = larva.Ok("build", "--check", "--timings", "--borrowcheck", "off", "Quoting.ant", "Main.ant");
        Assert.Contains(", quoted functions ", first);
        string kept = Assert.Single(data.Files("cache", "quotes"));
        Assert.Matches("^[0-9A-F]{32}\\.txt$", kept);
        Assert.Equal("T:(b.Size > 1)", File.ReadAllText(data.Of("cache", "quotes", kept)));

        string second = larva.Ok("build", "--check", "--timings", "--borrowcheck", "off", "Quoting.ant", "Main.ant");
        Assert.Contains(", quoted functions (kept) ", second);
        Assert.Equal([kept], data.Files("cache", "quotes"));

        // A translator that throws: its error is kept too, and said again by the next build.
        File.WriteAllText(Path.Combine(folder, "Main.ant"), main.Replace("Take(b => b.Size > 1)", "Bang(b => b.Size > 2)"));
        for (int build = 0; build < 2; build++)
        {
            var (code, output) = larva.Run("build", "--check", "--timings", "--borrowcheck", "off", "Quoting.ant", "Main.ant");
            Assert.Equal(1, code);
            Assert.Contains("error: [CompileWith(\"Tr.Boom\")]: the translator threw an exception", output);
        }
        Assert.Equal(2, data.Files("cache", "quotes").Length);
    }

    [Fact]
    public void A_program_built_twice_reads_its_caches_the_second_time()
    {
        if (!OperatingSystem.IsWindows())
            return; // the toolchain kept is MSVC's
        var (folder, larva) = Sources();
        var (code, first) = larva.Run("build", "-o", "app.exe", "--timings", "Program.ant");
        if (code != 0 && first.Contains("Visual Studio", StringComparison.Ordinal))
            return; // no MSVC on this machine
        Assert.True(code == 0, first);
        Assert.Contains("timings: System.Core (compiled now) ", first);
        var toolchain = data.Files("toolchain");
        Assert.Contains(toolchain, f => f.StartsWith("larva_rt-", StringComparison.Ordinal) && f.EndsWith(".obj", StringComparison.Ordinal));
        Assert.Contains(toolchain, f => f.StartsWith("vcvars-", StringComparison.Ordinal) && f.EndsWith(".env", StringComparison.Ordinal));
        Assert.Contains(toolchain, f => f.StartsWith("ntdll-crt-", StringComparison.Ordinal) && f.EndsWith(".lib", StringComparison.Ordinal));
        var times = toolchain.ToDictionary(f => f, f => File.GetLastWriteTimeUtc(data.Of("toolchain", f)));

        string second = larva.Ok("build", "-o", "app.exe", "--timings", "Program.ant");
        Assert.Contains("timings: System.Core (compiled library) ", second);
        Assert.Equal(toolchain, data.Files("toolchain"));
        foreach (var (file, time) in times)
            Assert.Equal(time, File.GetLastWriteTimeUtc(data.Of("toolchain", file)));
        Assert.True(File.Exists(Path.Combine(folder, "app.exe")));
    }

    /// <summary>
    /// The toolchain folder holds what it keeps (the runtime's object, the compiler's environment, ntdll's import library)
    /// and nothing else: the work files of making them stay out of it.
    /// </summary>
    [Fact]
    public void The_toolchain_cache_keeps_no_work_files()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (_, larva) = Sources();
        var (code, output) = larva.Run("build", "-o", "app.exe", "Program.ant");
        if (code != 0 && output.Contains("Visual Studio", StringComparison.Ordinal))
            return;
        Assert.True(code == 0, output);
        Assert.All(data.Files("toolchain"), f => Assert.Matches(@"^(larva_rt-[0-9A-F]{20}\.obj|vcvars-[0-9A-F]{20}\.env|ntdll-crt-[0-9A-F]{20}\.lib)$", f));
    }
}

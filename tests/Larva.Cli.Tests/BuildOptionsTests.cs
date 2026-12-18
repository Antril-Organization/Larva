namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva build</c> and <c>larva lib</c> over loose source files: their options, and what they say of an option, a
/// library or a program they cannot use.
/// </summary>
public sealed class BuildOptionsTests
{
    private const string Library = "into namespace Lib { public class Box { public static Get() : i32 { return 1; } } }\n";

    /// <summary>A folder of the shared world with a program and a library's source, and larva run there.</summary>
    private static (string Folder, LarvaProcess Larva) Sources()
    {
        var world = ProjectWorld.Shared;
        string folder = Path.Combine(world.World.Root, "loose-build-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Program.ant"), ProjectWorld.Program());
        File.WriteAllText(Path.Combine(folder, "lib.ant"), Library);
        return (folder, world.In(folder));
    }

    [Fact]
    public void Lib_says_what_it_needs()
    {
        var (folder, larva) = Sources();
        var (code, output) = larva.Run("lib", "lib.ant");
        Assert.Equal(2, code);
        Assert.Contains("usage: larva lib -o <Name.dll> [--borrowcheck enforce|warn|off] [--core <dir>] <source file>...", output);
        (code, output) = larva.Run("lib", "-o", "Lib.dll");
        Assert.Equal(2, code);
        Assert.NotEqual("", output.Trim());
        (code, output) = larva.Run("lib", "-o", "Lib.dll", "lib.ant", "--borrowcheck", "sometimes");
        Assert.Equal(2, code);
        Assert.Contains("larva: --borrowcheck is enforce, warn or off (not sometimes)", output);
        (code, output) = larva.Run("lib", "-o", "Lib.dll", "lib.txt");
        Assert.Equal(1, code);
        Assert.Contains("larva: lib.txt: no installed language reads .txt files (installed: Antril (.ant))", output);
        (code, output) = larva.Run("lib", "-o", "Lib.dll", "lib.ant", "--core", "nowhere");
        Assert.Equal(1, code);
        Assert.Contains("larva: System.Core not found (System.Core.dll next to larva, --core <library or folder>, or LARVA_CORE)", output);
        Assert.False(File.Exists(Path.Combine(folder, "Lib.dll")));
    }

    [Fact]
    public void Lib_takes_a_borrow_check_mode_and_makes_the_folder_of_its_output()
    {
        var (folder, larva) = Sources();
        foreach (string mode in new[] { "enforce", "warn", "off" })
        {
            string output = larva.Ok("lib", "-o", Path.Combine("out", mode, "Lib.dll"), "--borrowcheck", mode, "lib.ant");
            Assert.Contains("Lib.dll: 1 types", output);
            Assert.True(File.Exists(Path.Combine(folder, "out", mode, "Lib.dll")));
        }
        // The library is one a program builds against.
        File.WriteAllText(Path.Combine(folder, "Program.ant"), "import System;\nimport Lib;\ninto namespace App { Main() { Console.WriteLine(Box.Get()); } }\n");
        Assert.Contains("no errors", larva.Ok("build", "--check", Path.Combine("out", "warn", "Lib.dll"), "Program.ant"));
    }

    [Fact]
    public void Build_refuses_options_it_does_not_know()
    {
        var (folder, larva) = Sources();
        var (code, output) = larva.Run("build", "--borrowcheck", "sometimes", "Program.ant");
        Assert.Equal(2, code);
        Assert.Contains("larva: --borrowcheck is enforce, warn or off (not sometimes)", output);
        foreach (string[] arguments in new string[][] { ["build", "--backend", "quantum", "Program.ant"], ["build", "--target", "moon", "Program.ant"] })
        {
            (code, output) = larva.Run(arguments);
            Assert.True(code == 2, $"larva {string.Join(" ", arguments)} exited {code}");
            Assert.StartsWith("usage: larva build [--release] [-o <app.exe|lib.dll|app.js>] [--check]", output);
        }
        (code, output) = larva.Run("build", "--check", "--core", "nowhere", "Program.ant");
        Assert.Equal(1, code);
        Assert.Contains("larva: System.Core not found", output);
        Assert.False(Directory.Exists(Path.Combine(folder, "bin")));
    }

    [Fact]
    public void Build_without_sources_or_a_project_shows_its_usage()
    {
        var world = ProjectWorld.Shared;
        string folder = Path.Combine(world.World.Root, "empty-build-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        var (code, output) = world.In(folder).Run("build");
        Assert.Equal(2, code);
        Assert.StartsWith("usage: larva build [--release] [-o <app.exe|lib.dll|app.js>] [--check]", output);
    }

    [Fact]
    public void Build_names_a_library_that_is_not_there_or_is_not_one()
    {
        var (folder, larva) = Sources();
        var (code, output) = larva.Run("build", "--check", "Missing.lva", "Program.ant");
        Assert.Equal(1, code);
        Assert.Contains($"larva: {Path.Combine(folder, "Missing.lva")} not found", output);

        File.WriteAllText(Path.Combine(folder, "Junk.lva"), "junk");
        (code, output) = larva.Run("build", "--check", "Junk.lva", "Program.ant");
        Assert.Equal(1, code);
        Assert.Contains($"larva: {Path.Combine(folder, "Junk.lva")}: not a Larva HIR assembly (.lva)", output);
    }

    [Fact]
    public void Build_needs_an_entry_function_there_is()
    {
        var (folder, larva) = Sources();
        foreach (string entry in new[] { "App.Nothing.Main", "Nothing" })
        {
            var (code, output) = larva.Run("build", "--check", "--entry", entry, "Program.ant");
            Assert.Equal(1, code);
            Assert.Contains($"larva: --entry {entry}: no static function of that name without parameters (Namespace.Type.Function)", output);
        }
        // Sources without a Main check, but are no program.
        Assert.Contains("no errors", larva.Ok("build", "--check", "lib.ant"));
        var (noMain, said) = larva.Run("build", "-o", "lib.exe", "lib.ant");
        Assert.Equal(1, noMain);
        Assert.Contains("larva: the program has no Main (a library for C: --dll, with [Export] functions)", said);
        Assert.False(File.Exists(Path.Combine(folder, "lib.exe")));
    }

    [Fact]
    public void Build_shows_its_timings_when_asked()
    {
        var (_, larva) = Sources();
        string check = larva.Ok("build", "--check", "--timings", "--borrowcheck", "off", "Program.ant");
        Assert.Contains("no errors (1 file; System.Core (compiled", check);
        Assert.Contains("frontend ", check);
        if (!OperatingSystem.IsWindows())
            return; // the x64 back end writes Windows programs
        string built = larva.Ok("build", "-o", "app.exe", "--backend", "x64", "--timings", "Program.ant");
        Assert.Contains("app.exe (x64 back end, entry ", built);
        Assert.Contains("timings: System.Core (compiled", built);
        Assert.Contains("native (x64) ", built);
    }

    [Fact]
    public void Build_for_the_web_writes_the_module_its_runtime_and_its_page()
    {
        var (folder, larva) = Sources();
        string output = larva.Ok("build", "-o", "web.js", "--target", "wasm", "--timings", "Program.ant");
        Assert.Contains("web.wasm, web.js, web.html (", output);
        Assert.Contains("timings: ", output);
        Assert.Contains("native (wasm) ", output);
        foreach (string file in new[] { "web.wasm", "web.js", "web.html" })
            Assert.True(new FileInfo(Path.Combine(folder, file)).Length > 0, file);
    }
}

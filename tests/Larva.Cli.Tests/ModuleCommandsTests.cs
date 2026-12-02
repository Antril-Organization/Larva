using System.Diagnostics;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva link</c>, <c>larva dis</c>, <c>larva run &lt;module.lvm&gt;</c> and <c>larva native</c> over a real object
/// (<see cref="IrObjects.Calc"/>): a program linked, printed, run on the VM with arguments, and compiled to native code by
/// each back end, and what they say of what they cannot do. larva's data folder is the test's own (the toolchain cache a
/// native program needs is kept there).
/// </summary>
public sealed class ModuleCommandsTests : IDisposable
{
    private readonly IsolatedData data = new("modules-data");
    private readonly string? previousStats = Environment.GetEnvironmentVariable("LARVA_STATS");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LARVA_STATS", previousStats);
        data.Dispose();
    }

    /// <summary>A folder of a bench with <c>calc.lvo</c> in it, and larva run there.</summary>
    private static (string Folder, LarvaProcess Larva) Calc()
    {
        var bench = new Bench("modules");
        string folder = bench.Folder("here");
        IrObjects.Calc(Path.Combine(folder, "calc.lvo"));
        return (folder, bench.In("here"));
    }

    [Fact]
    public void Link_writes_a_module_that_dis_prints_and_run_runs()
    {
        var (folder, larva) = Calc();
        string linked = larva.Ok("link", "-o", "calc.lvm", "calc.lvo");
        Assert.Matches(@"^linked 1 object\(s\) into calc\.lvm \(\d+ functions\)\r?\n$", linked);
        Assert.True(File.Exists(Path.Combine(folder, "calc.lvm")));

        string printed = larva.Ok("dis", "calc.lvm");
        Assert.Contains("main", printed);

        // The entry's result is printed; the VM under GC stress gives the same.
        Assert.Equal("42", larva.Ok("run", "calc.lvm").Trim());
        Assert.Equal("42", larva.Ok("run", "calc.lvm", "--gc-stress").Trim());

        // Another entry, given its arguments on the command line (integers here).
        Assert.Contains("into add.lvm", larva.Ok("link", "-o", "add.lvm", "--entry", "add", "calc.lvo"));
        Assert.Equal("42", larva.Ok("run", "add.lvm", "40", "2").Trim());
        Assert.Contains("add", larva.Ok("dis", "add.lvm"));
    }

    [Fact]
    public void Run_shows_the_vm_s_statistics_when_asked()
    {
        var (_, larva) = Calc();
        larva.Ok("link", "-o", "calc.lvm", "calc.lvo");
        Environment.SetEnvironmentVariable("LARVA_STATS", "1");
        var (code, output) = larva.Run("run", "calc.lvm");
        Assert.Equal(0, code);
        var lines = output.Trim().ReplaceLineEndings("\n").Split('\n');
        Assert.Equal("42", lines[0]);
        Assert.True(lines.Length > 1, "the statistics follow the result: " + output);
    }

    [Fact]
    public void Link_and_run_say_what_stops_a_module()
    {
        var (_, larva) = Calc();
        larva.Ok("link", "-o", "quotient.lvm", "--entry", "quotient", "calc.lvo");
        // A library linked without an entry (none of that name: a program would be refused).
        larva.Ok("link", "-o", "library.lvm", "--library", "--entry", "none", "calc.lvo");
        var cases = new (string[] Arguments, string Message)[]
        {
            (["link", "-o", "none.lvm", "--entry", "none", "calc.lvo"], "link error: no entry function `none` (build a library to link without one)"),
            (["run", "quotient.lvm", "7", "0"], "larva: division by zero"),
            (["run", "quotient.lvm", "7", "seven"], "larva: cannot parse argument `seven` (expected an integer, a float or true/false)"),
            (["run", "library.lvm"], "larva: the module has no entry function"),
        };
        foreach (var (arguments, message) in cases)
        {
            var (code, output) = larva.Run(arguments);
            Assert.True(code == 1, $"larva {string.Join(" ", arguments)} exited {code}: {output}");
            Assert.Equal(message, output.Trim().ReplaceLineEndings("\n").Split('\n')[0]);
        }
        Assert.False(File.Exists(Path.Combine(larva.WorkingDirectory, "none.lvm")));
        Assert.Equal("3", larva.Ok("run", "quotient.lvm", "7", "2").Trim());
    }

    [Fact]
    public void Native_compiles_an_object_with_each_back_end()
    {
        if (!OperatingSystem.IsWindows())
            return; // the x64 back end writes COFF objects
        var (folder, larva) = Calc();
        string direct = larva.Ok("native", "-o", "direct.obj", "--backend", "x64", "--no-bce", "calc.lvo");
        Assert.StartsWith("compiled 1 object(s) to direct.obj (obj, direct x86-64 back end, ", direct);
        Assert.True(new FileInfo(Path.Combine(folder, "direct.obj")).Length > 0);

        foreach (var (emit, file) in new[] { ("obj", "calc.obj"), ("asm", "calc.s"), ("ll", "calc.ll") })
        {
            string output = larva.Ok("native", "-o", file, "--emit", emit, "-O1", "calc.lvo");
            Assert.StartsWith($"compiled 1 object(s) to {file} ({emit}, ", output);
            Assert.Contains(", O1; bounds checks: ", output);
            Assert.True(new FileInfo(Path.Combine(folder, file)).Length > 0, file);
        }
        Assert.Contains("main", File.ReadAllText(Path.Combine(folder, "calc.ll")));
    }

    [Fact]
    public void Native_refuses_what_a_back_end_cannot_do()
    {
        var (folder, larva) = Calc();
        var cases = new (string[] Arguments, string Message)[]
        {
            (["native", "-o", "x.s", "--backend", "x64", "--emit", "asm", "calc.lvo"], "larva: the x64 back end emits objects only (--emit obj, no Polly)"),
            (["native", "-o", "x.obj", "--backend", "x64", "--polly", "calc.lvo"], "larva: the x64 back end emits objects only (--emit obj, no Polly)"),
            (["native", "-o", "x.obj", "--backend", "arm", "calc.lvo"], "larva: unknown --backend arm (llvm or x64)"),
            (["native", "-o", "x.exe", "--exe", "--backend", "arm", "calc.lvo"], "larva: unknown --backend arm (llvm or x64)"),
            (["native", "-o", "x.wat", "--emit", "wat", "calc.lvo"], "larva: unknown --emit wat (obj, asm or ll)"),
        };
        foreach (var (arguments, message) in cases)
        {
            var (code, output) = larva.Run(arguments);
            Assert.True(code == 2, $"larva {string.Join(" ", arguments)} exited {code}: {output}");
            Assert.Equal(message, output.Trim());
        }
        Assert.Equal(["calc.lvo"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    /// <summary>
    /// An object linked into a program with the C runtime (MSVC): the compiled runtime and the compiler's environment are
    /// kept in the toolchain folder of larva's data folder, and the program prints its main's result.
    /// </summary>
    [Fact]
    public void Native_exe_links_a_program_and_keeps_the_toolchain_in_the_data_folder()
    {
        if (!OperatingSystem.IsWindows())
            return; // MSVC links the program
        var (folder, larva) = Calc();
        foreach (string backend in new[] { "llvm", "x64" })
        {
            string exe = $"calc-{backend}.exe";
            var (code, output) = larva.Run("native", "-o", exe, "--exe", "--backend", backend, "calc.lvo");
            if (code != 0 && output.Contains("Visual Studio", StringComparison.Ordinal))
                return; // no MSVC on this machine
            Assert.True(code == 0, $"larva native --exe --backend {backend} exited {code}: {output}");
            Assert.StartsWith("linked 1 object(s) into ", output);
            using var program = Process.Start(new ProcessStartInfo(Path.Combine(folder, exe)) { UseShellExecute = false, RedirectStandardOutput = true })!;
            string printed = program.StandardOutput.ReadToEnd();
            Assert.True(program.WaitForExit(60_000));
            Assert.Equal(0, program.ExitCode);
            Assert.Equal("42", printed.Trim());
        }
        var kept = data.Files("toolchain");
        Assert.Contains(kept, f => f.StartsWith("larva_rt-", StringComparison.Ordinal) && f.EndsWith(".obj", StringComparison.Ordinal));
        Assert.Contains(kept, f => f.StartsWith("vcvars-", StringComparison.Ordinal) && f.EndsWith(".env", StringComparison.Ordinal));
    }
}

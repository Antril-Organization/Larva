using Larva.Native;

namespace Larva.Tests;

/// <summary>
/// The C toolchain (MSVC) as Larva finds and drives it: where it is looked for, and what a build answers when the
/// toolchain is not what it says (a vcvars that fails) or the compiler refuses the source: a failure with a log, never
/// an exception, and nothing left behind.
/// </summary>
public sealed class ToolchainTests : IDisposable
{
    private readonly string? configured = Environment.GetEnvironmentVariable("LARVA_VCVARS");
    private readonly string? map = Environment.GetEnvironmentVariable("LARVA_MAP");
    private readonly string folder = TestEnvironment.TempFolder("toolchain");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LARVA_VCVARS", configured);
        Environment.SetEnvironmentVariable("LARVA_MAP", map);
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    /// <summary>A toolchain whose vcvars64.bat fails (as a broken installation's does): a path with a space, like the real one.</summary>
    private Toolchain Broken()
    {
        string vcvars = Path.Combine(folder, "no tools", "vcvars64.bat");
        Directory.CreateDirectory(Path.GetDirectoryName(vcvars)!);
        File.WriteAllText(vcvars, "@echo off\r\necho the tools are not here 1>&2\r\nexit /b 1\r\n");
        Environment.SetEnvironmentVariable("LARVA_VCVARS", vcvars);
        var toolchain = Toolchain.Find();
        Assert.NotNull(toolchain);
        Assert.Equal(vcvars, toolchain.VcVars);
        return toolchain;
    }

    [Fact]
    public void Larva_vcvars_names_the_toolchain_or_there_is_none()
    {
        Environment.SetEnvironmentVariable("LARVA_VCVARS", Path.Combine(folder, "missing", "vcvars64.bat"));
        Assert.Null(Toolchain.Find()); // configured and not there: no other is looked for
        string vcvars = Path.Combine(folder, "vcvars64.bat");
        File.WriteAllText(vcvars, "@echo off\r\n");
        Environment.SetEnvironmentVariable("LARVA_VCVARS", vcvars);
        Assert.Equal(vcvars, Toolchain.Find()?.VcVars);
        Assert.Contains("LARVA_VCVARS", Toolchain.Missing);
        Assert.Contains("Desktop development with C++", Toolchain.Missing);
    }

    [Fact]
    public void The_runtime_source_is_embedded()
    {
        string source = Toolchain.RuntimeSource();
        Assert.Contains("larva_gc_new", source);
        Assert.Contains("larva_panic", source);
        Assert.Equal("larva_rt.dll", Toolchain.RuntimeDll);
    }

    [Fact]
    public void A_toolchain_that_fails_gives_a_failure_and_no_output()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "MSVC is driven on Windows only");
        var toolchain = Broken();
        string source = Path.Combine(folder, "host.c"), executable = Path.Combine(folder, "out", "program.exe"), dll = Path.Combine(folder, "library.dll");
        File.WriteAllText(source, "int main(void) { return 0; }\n");
        string[] objects = [Path.Combine(folder, "missing.obj")];
        Environment.SetEnvironmentVariable("LARVA_MAP", "1");

        var results = new (string Name, (bool Success, string Log) Result, string Output)[]
        {
            ("Link", toolchain.Link(objects, executable), executable),
            ("LinkDll", toolchain.LinkDll(objects, dll, ["exported", "with space"]), dll),
            ("CompileHost", toolchain.CompileHost(source, executable, []), executable),
            ("BuildRuntime", toolchain.BuildRuntime(Path.Combine(folder, "runtime")), Path.Combine(folder, "runtime", Toolchain.RuntimeDll)),
            ("ImportLibrary", toolchain.ImportLibrary(dll, ["exported"], Path.Combine(folder, "library.lib")), Path.Combine(folder, "library.lib")),
        };
        foreach (var (name, result, output) in results)
        {
            Assert.False(result.Success, name);
            Assert.False(File.Exists(output), name + " left " + output);
        }
        Assert.True(Directory.Exists(Path.Combine(folder, "runtime")), "BuildRuntime makes its folder");
        Assert.Empty(Directory.GetFiles(Path.GetTempPath(), "larva-vcvars-*.bat")); // the script that reads the environment is removed
    }

    [Fact]
    public void A_source_the_compiler_refuses_gives_its_errors()
    {
        Environment.SetEnvironmentVariable("LARVA_VCVARS", configured);
        var toolchain = Toolchain.Find();
        Assert.SkipWhen(toolchain is null, Toolchain.Missing);
        string source = Path.Combine(folder, "bad host.c"), executable = Path.Combine(folder, "bad host.exe");
        File.WriteAllText(source, "int main(void) { return undeclared_name; }\n");
        var (success, log) = toolchain!.CompileHost(source, executable, []);
        Assert.False(success);
        Assert.Contains("undeclared_name", log);
        Assert.False(File.Exists(executable));

        // And one it takes: the host runs.
        File.WriteAllText(source, "int main(void) { return 7; }\n");
        (success, log) = toolchain.CompileHost(source, executable, []);
        Assert.True(success, log);
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable) { UseShellExecute = false })!;
        process.WaitForExit(60_000);
        Assert.Equal(7, process.ExitCode);

        // A link of an object that is not there fails with the linker's message.
        (success, log) = toolchain.Link([Path.Combine(folder, "missing.obj")], Path.Combine(folder, "linked.exe"));
        Assert.False(success);
        Assert.Contains("missing.obj", log);
    }
}

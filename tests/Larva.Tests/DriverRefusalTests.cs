using System.Diagnostics;
using Larva.Driver;
using Larva.IR;
using Larva.IR.Linking;
using Larva.Native;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The build driver when a build cannot be made, and what it says: no C toolchain where the environment points, an
/// entry an executable cannot start at, a plugin that is not one, a WebAssembly linker that fails or is found on the
/// PATH; and the listing of what LLVM made of a program (LARVA_DUMP).
/// </summary>
public sealed class DriverRefusalTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64;
    private static readonly CompilationOptions Manual = new() { BorrowCheck = BorrowCheckMode.Off, Gc = GcConfig.Manual };

    private static LarvaObject Object(IrModule module)
    {
        var compiled = Compiler.CompileObject(module, Manual);
        Assert.True(compiled.Success, string.Join("\n", compiled.TypeErrors.Select(e => e.ToString()).Concat(compiled.Diagnostics.Select(d => d.ToString()))));
        return compiled.Object!;
    }

    private static LinkResult Linked(IrModule module, string entry = "main")
    {
        var linked = Linker.Link([Object(module)], new LinkOptions { Entry = entry, Compilation = Manual, LowerToIl = false });
        Assert.True(linked.Success, string.Join("\n", linked.Errors));
        return linked;
    }

    /// <summary>fn main() -> i64 { 7 }</summary>
    private static IrModule Seven(string name = "seven")
    {
        var f = new FunctionBuilder("main", I64);
        f.Assign(FunctionBuilder.ReturnPlace, Int(7, I64)).Return();
        return new IrModule([], [f.Build()]) { Name = name };
    }

    /// <summary>A program whose entry has the given signature (its result zero).</summary>
    private static IrModule EntryOf(IrType result, params IrType[] parameters)
    {
        var f = new FunctionBuilder("main", result);
        foreach (var parameter in parameters)
            f.Argument(parameter);
        f.Assign(FunctionBuilder.ReturnPlace, Rvalue.ZeroFiller(result)).Return();
        return new IrModule([new StructDef("Point", I32, I32)], [f.Build()]) { Name = "app" };
    }

    /// <summary>Runs <paramref name="action"/> with an environment variable set, and puts back what it was.</summary>
    private static void With(string variable, string? value, Action action)
    {
        string? before = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, value);
            action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, before);
        }
    }

    // ── No toolchain ───────────────────────────────────────────────

    [Fact]
    public void Without_the_c_toolchain_the_environment_names_no_native_build_starts()
    {
        string folder = TestEnvironment.TempFolder("no-toolchain");
        var linked = Linked(Seven());
        With("LARVA_VCVARS", Path.Combine(folder, "not-here", "vcvars64.bat"), () =>
        {
            Assert.Null(Toolchain.Find());
            Assert.Equal((false, Toolchain.Missing), ExecutableBuilder.Build(linked, Path.Combine(folder, "seven.exe")));
            Assert.Equal((false, Toolchain.Missing), ExecutableBuilder.BuildLibrary(linked, Path.Combine(folder, "seven.dll")));
            Assert.Equal((null, Toolchain.Missing), NativeLibraryBuilder.BuildLibraries([Object(Seven())], [], Path.Combine(folder, "libraries")));
            Assert.Equal((false, Toolchain.Missing), NativeLibraryBuilder.BuildProgram(linked, [], Path.Combine(folder, "program.exe")));
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal((false, Toolchain.Missing), OpenWorldBuilder.BuildProgram(linked, Path.Combine(folder, "open.exe"), "identity"));
                Assert.Equal((false, Toolchain.Missing), OpenWorldBuilder.BuildPlugin(linked, Path.Combine(folder, "plugin.dll"), "identity"));
            }
        });
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    // ── Entries ────────────────────────────────────────────────────

    [Fact]
    public void An_executable_starts_at_a_function_of_at_most_four_numbers_that_gives_a_number_or_nothing()
    {
        string Refused(LinkResult linked) => Assert.Throws<InvalidOperationException>(() => ExecutableEntry.AddWrappers(linked)).Message;

        Assert.Equal("entry `app::main` takes 5 arguments; executables pass at most 4", Refused(Linked(EntryOf(I64, I64, I64, I64, I64, I64))));
        Assert.Equal("entry `app::main` takes a `*mut u8`; executables pass integers, bools or floats", Refused(Linked(EntryOf(I64, I64, IrType.PtrMut(IrType.U8)))));
        Assert.StartsWith("entry `app::main` returns `", Refused(Linked(EntryOf(IrType.Struct(0)))));
        Assert.EndsWith("`; executables print integers, bools, floats or nothing", Refused(Linked(EntryOf(IrType.Struct(0)))));
        Assert.Equal("entry `app::main` returns `*mut u8`; executables print integers, bools, floats or nothing", Refused(Linked(EntryOf(IrType.PtrMut(IrType.U8)))));

        var linked = Linked(Seven());
        Assert.Equal("an executable needs a linked program with an entry function", Refused(linked with { Entry = null }));
        Assert.Equal("an executable needs a linked program with an entry function", Refused(linked with { Merged = null }));
        Assert.Equal("entry `seven::other` not found", Refused(linked with { Entry = "seven::other" }));
        Assert.Equal("a native library needs a linked program", Assert.Throws<InvalidOperationException>(() => ExecutableEntry.AddLibraryStubs(linked with { Merged = null })).Message);

        // Four numbers of any kind, and any number or nothing back: accepted, with the three functions the runtime's main calls.
        foreach (var result in new[] { Unit, IrType.Bool, IrType.U8, IrType.F64, I64 })
        {
            var accepted = Linked(EntryOf(result, IrType.Bool, IrType.F32, IrType.U8, I64));
            var wrapped = ExecutableEntry.AddWrappers(accepted);
            Assert.Equal(["larva_entry", "larva_entry_f64", "larva_entry_info"], wrapped.Merged!.Functions[^3..].Select(f => f.Name));
            Assert.Equal(accepted.Roots.Count + 3, wrapped.Roots.Count);
        }
    }

    [Fact]
    public void A_build_refuses_an_entry_an_executable_cannot_start_at()
    {
        string folder = TestEnvironment.TempFolder("bad-entry");
        var linked = Linked(EntryOf(I64, I64, I64, I64, I64, I64));
        const string TooMany = "entry `app::main` takes 5 arguments; executables pass at most 4";

        // WebAssembly through LLVM: with a linker to be found, the entry is what stops it.
        string linker = Path.Combine(folder, "wasm-ld.exe");
        File.WriteAllText(linker, "");
        With(WasmBuilder.LinkerVariable, linker, () => Assert.Equal((null, TooMany), WasmBuilder.Build(linked, Path.Combine(folder, "app.wasm"), llvm: true)));

        Assert.SkipWhen(Toolchain.Find() is null, Toolchain.Missing);
        Assert.Equal((false, TooMany), ExecutableBuilder.Build(linked, Path.Combine(folder, "app.exe")));
        Assert.Equal((false, TooMany), ExecutableBuilder.Build(linked, Path.Combine(folder, "app.exe"), new ExecutableOptions { Backend = Backend.X64 }));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal((false, TooMany), OpenWorldBuilder.BuildProgram(linked, Path.Combine(folder, "open.exe"), "identity"));
            // A plugin is what was lowered as one: it has a `$Plugin.Main`.
            Assert.Equal((false, "the plugin has no $Plugin.Main (it was not lowered as a plugin)"), OpenWorldBuilder.BuildPlugin(Linked(Seven()), Path.Combine(folder, "plugin.dll"), "identity"));
        }
        Assert.Equal([linker], Directory.GetFileSystemEntries(folder));
    }

    // ── The WebAssembly linker ─────────────────────────────────────

    [Fact]
    public void The_wasm_linker_is_looked_for_on_the_path_when_the_environment_names_none()
    {
        string folder = TestEnvironment.TempFolder("wasm-ld-on-path");
        string name = OperatingSystem.IsWindows() ? "wasm-ld.exe" : "wasm-ld";
        string here = Path.Combine(folder, name);
        File.WriteAllText(here, "");
        string empty = Path.Combine(folder, "empty");
        Directory.CreateDirectory(empty);
        With(WasmBuilder.LinkerVariable, null, () =>
        {
            // The first folder of the PATH that has it; empty entries of the PATH are skipped.
            With("PATH", string.Join(Path.PathSeparator, "", empty, folder), () => Assert.Equal(here, WasmBuilder.FindLinker()));
            // Not on the PATH: where LLVM is usually installed, or nowhere.
            string? installed = new[] { @"C:\Program Files\LLVM\bin\wasm-ld.exe", "/usr/bin/wasm-ld", "/usr/local/bin/wasm-ld", "/opt/homebrew/opt/llvm/bin/wasm-ld" }.FirstOrDefault(File.Exists);
            With("PATH", empty, () => Assert.Equal(installed, WasmBuilder.FindLinker()));
        });
    }

    [Fact]
    public void A_wasm_linker_that_fails_ends_the_build_with_what_it_said()
    {
        // `where.exe` stands in for wasm-ld: given the linker's arguments it finds nothing and fails.
        string where = Path.Combine(Environment.SystemDirectory, "where.exe");
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(where), "uses where.exe as a linker that fails");
        string folder = TestEnvironment.TempFolder("wasm-ld-fails");
        string output = Path.Combine(folder, "seven.wasm");
        With(WasmBuilder.LinkerVariable, where, () =>
        {
            var (files, message) = WasmBuilder.Build(Linked(Seven()), output, llvm: true);
            Assert.Null(files);
            Assert.StartsWith("wasm-ld failed\n", message);
        });
        // Nothing of a failed build is left: no module, no page, no glue.
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    // ── LARVA_DUMP ─────────────────────────────────────────────────

    [Fact]
    public void Larva_dump_writes_the_llvm_ir_and_the_assembly_of_the_program_beside_building_it()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "builds a Windows executable");
        Assert.SkipWhen(Toolchain.Find() is null, Toolchain.Missing);
        string folder = TestEnvironment.TempFolder("dump");
        string exe = Path.Combine(folder, "seven.exe"), dump = Path.Combine(folder, "listing");
        With("LARVA_DUMP", dump, () =>
        {
            var (built, message) = ExecutableBuilder.Build(Linked(Seven()), exe, new ExecutableOptions { Compilation = Manual });
            Assert.True(built, message);
            Assert.Equal($"{exe} (llvm back end, O2, entry seven::main)", message);
        });
        // The folder is made; the files are named after the executable.
        Assert.Equal(["seven.ll", "seven.s"], Directory.GetFiles(dump).Select(Path.GetFileName).Order());
        string ir = File.ReadAllText(Path.Combine(dump, "seven.ll")), assembly = File.ReadAllText(Path.Combine(dump, "seven.s"));
        Assert.Contains("larva_entry", ir);
        Assert.Contains("define ", ir);
        Assert.Contains("larva_entry", assembly);
        Assert.Contains("ret", assembly);

        // The executable is the program all the same: it prints what its entry returns.
        using var process = Process.Start(new ProcessStartInfo(exe) { RedirectStandardOutput = true, UseShellExecute = false })!;
        string printed = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal((0, "7"), (process.ExitCode, printed.Trim()));

        // Without the variable nothing is listed.
        string quiet = Path.Combine(folder, "quiet.exe");
        With("LARVA_DUMP", null, () => Assert.True(ExecutableBuilder.Build(Linked(Seven()), quiet, new ExecutableOptions { Compilation = Manual }).Success));
        Assert.Equal(2, Directory.GetFiles(dump).Length);
    }
}

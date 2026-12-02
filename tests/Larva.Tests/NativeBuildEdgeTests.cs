using System.Numerics;
using Larva.Driver;
using Larva.IR;
using Larva.IR.Linking;
using Larva.Llvm;
using Larva.Native;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// Builds that end before any tool runs, with the reason: a back end that refuses the program, a linker that is not
/// where the environment says; and LLVM's code for targets without the in-process runtime's inline fast paths.
/// </summary>
public sealed class NativeBuildEdgeTests : CheckedTest
{
    private static LinkResult Linked(IrModule module)
    {
        var options = new CompilationOptions { BorrowCheck = BorrowCheckMode.Off, Gc = GcConfig.Manual };
        var compiled = Compiler.CompileObject(module, options);
        if (!compiled.Success)
            throw new InvalidOperationException(string.Join("\n", compiled.TypeErrors.Select(e => e.ToString()).Concat(compiled.Diagnostics.Select(d => d.ToString()))));
        var linked = Linker.Link([compiled.Object!], new LinkOptions { Entry = "main", Compilation = options });
        if (!linked.Success)
            throw new InvalidOperationException(string.Join("\n", linked.Errors));
        return linked;
    }

    /// <summary>fn main() { let a = box [i32; 4]; let i: i128 = 1; a[i] = 9; print a[i] }  — the VM and LLVM index with it; the x86-64 back end does not.</summary>
    private static IrModule WideIndexProgram()
    {
        var f = new FunctionBuilder("main", IrType.Unit);
        int index = f.Local(IrType.I128, "i", mutable: true), r = f.Local(IrType.I32, "r"), array = f.Local(IrType.Box(IrType.ArrayOf(IrType.I32)), "a");
        f.Assign(index, Int(1, IrType.I128)).Assign(array, Rvalue.NewArray(AllocKind.Box, IrType.I32, Int(4, IrType.I64)))
         .Assign(new Place(array).Deref().Index(index), Int(9)).Assign(r, Copy(new Place(array).Deref().Index(index)));
        WasmVmTest.Show(f, Copy(r), IrType.I32);
        f.Return();
        return new IrModule([], [f.Build()]) { Name = "wideindex" };
    }

    /// <summary>What the x86-64 back end refuses ends the build with its message (no object, no linker run), where LLVM's and the VM run the program.</summary>
    [Fact]
    public void A_program_the_x64_back_end_refuses_is_not_built()
    {
        var module = WideIndexProgram();
        Check("the VM runs it: 9", WasmVmTest.Vm(module, GcConfig.Manual).Trim() == "9");
        if (OperatingSystem.IsWindows())
            Check("LLVM's code runs it: 9", NativeVmTest.RunLlvm(module, GcConfig.Manual).Trim() == "9");
        Assert.SkipWhen(Toolchain.Find() is null, Toolchain.Missing);
        string exe = Path.Combine(TestEnvironment.TempFolder("refused"), "wideindex.exe");
        var (built, message) = ExecutableBuilder.Build(Linked(module), exe, new ExecutableOptions { Backend = Backend.X64, Compilation = CompilationOptions.Default with { Gc = GcConfig.Manual } });
        Check("the build fails with the back end's message", !built && message.Contains("index of type `i128` is not supported by the direct x86-64 back end"), message);
        Check("nothing was written", !File.Exists(exe));
    }

    /// <summary>LARVA_WASM_LD names the linker: when no file is there, an LLVM build for WebAssembly says wasm-ld is missing (the PATH is not searched).</summary>
    [Fact]
    public void A_configured_wasm_linker_that_is_missing_ends_the_build()
    {
        string? before = Environment.GetEnvironmentVariable(WasmBuilder.LinkerVariable);
        string folder = TestEnvironment.TempFolder("no-wasm-ld");
        try
        {
            Environment.SetEnvironmentVariable(WasmBuilder.LinkerVariable, Path.Combine(folder, "not-here", "wasm-ld.exe"));
            Check("no linker is found", WasmBuilder.FindLinker() is null, WasmBuilder.FindLinker());
            var (files, message) = WasmBuilder.Build(Linked(BasicProgramWithMain()), Path.Combine(folder, "program.wasm"), llvm: true);
            Check("the build says so", files is null && message == WasmBuilder.MissingLinker, message);
            string here = Path.Combine(folder, "wasm-ld.exe");
            File.WriteAllText(here, "");
            Environment.SetEnvironmentVariable(WasmBuilder.LinkerVariable, here);
            Check("a file that is there is the linker", WasmBuilder.FindLinker() == here, WasmBuilder.FindLinker());
        }
        finally
        {
            Environment.SetEnvironmentVariable(WasmBuilder.LinkerVariable, before);
        }
    }

    /// <summary>
    /// LLVM's WebAssembly calls compiler-rt for what WebAssembly has no instruction for: a 128-bit shift by an amount it
    /// does not know (__ashlti3, __lshrti3, __ashrti3), a float remainder (fmod, fmodf); a float to a 128-bit integer goes
    /// to the runtime's larva_float_conv. Each runs and gives what the VM gives (saturating: NaN is 0, beyond the range
    /// the nearest end).
    /// </summary>
    [Fact]
    public void Llvm_webassembly_runs_wide_shifts_float_remainders_and_wide_saturating_conversions()
    {
        var f = new FunctionBuilder("main", IrType.Unit);
        void ShowWide(Operand value, IrType type)
        {
            int high = f.Temp(type);
            WasmVmTest.Show(f, value, IrType.I64);
            f.Assign(high, Rvalue.Binary(BinaryOp.Shr, value, Int(64, type)));
            WasmVmTest.Show(f, Copy(high), IrType.I64);
        }
        foreach (var type in new[] { IrType.I128, IrType.U128 })
        {
            int a = f.Local(type, "a", mutable: true), n = f.Local(type, "n", mutable: true), r = f.Local(type, "r", mutable: true);
            foreach (var (value, amount) in new[] { (BigInteger.One, 100), (BigInteger.Pow(2, 127) + 12345, 3), (-BigInteger.One, 127), (BigInteger.Pow(3, 70), 64) })
            {
                f.Assign(a, Int(WasmVmTest.Wrap(value, type), type)).Assign(n, Int(amount, type));
                foreach (var op in new[] { BinaryOp.Shl, BinaryOp.Shr })
                {
                    f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(n)));
                    ShowWide(Copy(r), type);
                }
            }
        }
        foreach (var type in new[] { IrType.F32, IrType.F64 })
        {
            int x = f.Local(type, "x", mutable: true), y = f.Local(type, "y", mutable: true), r = f.Local(type, "r", mutable: true);
            foreach (var (a, b) in new[] { (7.5, 2.0), (-7.5, 2.0), (1e30, 3.0), (5.0, 0.0), (0.1, 1e-30) })
            {
                f.Assign(x, type == IrType.F32 ? Float32((float)a) : Float(a)).Assign(y, type == IrType.F32 ? Float32((float)b) : Float(b))
                 .Assign(r, Rvalue.Binary(BinaryOp.Rem, Copy(x), Copy(y)));
                WasmVmTest.Show(f, Copy(r), type);
            }
        }
        foreach (var from in new[] { IrType.F32, IrType.F64 })
        {
            int x = f.Local(from, "v", mutable: true);
            foreach (var to in new[] { IrType.I128, IrType.U128 })
            {
                int r = f.Local(to, "w", mutable: true);
                foreach (double value in new[] { 1e30, -1e30, 1e39, -1e39, double.PositiveInfinity, double.NegativeInfinity, double.NaN, -5.5, 12345.75 })
                {
                    f.Assign(x, from == IrType.F32 ? Float32((float)value) : Float(value)).Assign(r, Rvalue.Cast(Copy(x), to));
                    ShowWide(Copy(r), to);
                }
            }
        }
        f.Return();
        var module = new IrModule([], [f.Build()]) { Name = "wideops" };
        string expected = WasmVmTest.Vm(module, GcConfig.Manual);
        Assert.SkipWhen(WasmBuilder.FindLinker() is null, WasmBuilder.MissingLinker);
        string output = Path.Combine(TestEnvironment.TempFolder("llvm-wasm-wide"), "wideops.wasm");
        var (files, message) = WasmBuilder.Build(Linked(module), output, new ExecutableOptions { OptimizationLevel = 0 }, llvm: true);
        Check("LLVM builds it for WebAssembly", files is not null, message);
        Require();
        var start = new System.Diagnostics.ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.ChangeExtension(output, ".js"));
        System.Diagnostics.Process process;
        try { process = System.Diagnostics.Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception) { Assert.Skip("node is not installed"); return; }
        using (process)
        {
            var errors = process.StandardError.ReadToEndAsync();
            string printed = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Check("the module instantiates and runs", process.ExitCode == 0, $"exit {process.ExitCode}: {errors.Result}");
            var got = WasmTests.Lines(printed);
            var want = WasmTests.Lines(expected);
            Check("it prints what the VM prints", got.SequenceEqual(want), WasmVmTest.Difference(got, want));
        }
    }

    private static IrModule BasicProgramWithMain()
    {
        var f = new FunctionBuilder("main", IrType.Unit);
        WasmVmTest.Show(f, Int(7, IrType.I64), IrType.I64);
        f.Return();
        return new IrModule([], [f.Build()]) { Name = "seven" };
    }

    /// <summary>
    /// Reference counts for a target without inline safepoints (WebAssembly): a retain and a release are calls to the
    /// runtime, where native targets count in the object's header and call only when a count reaches zero.
    /// </summary>
    [Fact]
    public void Reference_counts_are_runtime_calls_for_webassembly()
    {
        // fn share() -> i32 { let a = gc Point{1, 2}; let b = a; b.y + a.x }
        var handle = IrType.Gc(IrType.Struct(0));
        var f = new FunctionBuilder("share", IrType.I32);
        int p = f.Local(IrType.Struct(0), "p", mutable: true), first = f.Local(handle, "a"), second = f.Local(handle, "b");
        f.Assign(new Place(p).Field(0), Int(1)).Assign(new Place(p).Field(1), Int(2)).Assign(first, Rvalue.Gc(Copy(p))).Assign(second, Copy(first))
         .Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(new Place(second).Deref().Field(1)), Copy(new Place(first).Deref().Field(0)))).Return();
        var module = new IrModule([new StructDef("Point", IrType.I32, IrType.I32)], [f.Build()]);
        string Ir(string? triple)
        {
            var result = LlvmBackend.Compile(module, new LlvmOptions { Compilation = CompilationOptions.Default with { Gc = GcConfig.RefCount }, OptimizationLevel = 0, Triple = triple });
            if (!result.Success)
                throw new InvalidOperationException(result.ToString());
            using var program = result.Program!;
            return program.IrText;
        }
        string Calls(string ir) => string.Join(" | ", ir.Split('\n').Where(l => l.Contains("call") && l.Contains("larva_")).Select(l => l.Trim()).Take(12));
        string wasm = Ir(LlvmBackend.Wasm64);
        Check("WebAssembly: larva_gc_retain and larva_gc_release are called", wasm.Contains("call void @larva_gc_retain(") && wasm.Contains("call void @larva_gc_release("), Calls(wasm));
        Check("WebAssembly: no count is kept inline", !wasm.Contains("call void @larva_rc_dead("), Calls(wasm));
        string native = Ir(null);
        Check("native: the count is kept in the header, and larva_rc_dead called at zero", native.Contains("@larva_rc_dead(") && !native.Contains("call void @larva_gc_retain("), Calls(native));
    }
}

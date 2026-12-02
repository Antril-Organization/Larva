using Larva.IR;
using Larva.Llvm;
using Larva.Native;
using Larva.Runtime.Vm;
using Larva.X64;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// A test of the native code generators against the interpreter: a program's <c>main</c> prints its results, and the
/// code of the direct x86-64 back end and of LLVM (its JIT), run in this process on the in-process runtime, must print
/// what the VM prints (the VM is the reference). Programs here never panic: a panic of the in-process runtime ends the
/// process.
/// </summary>
public abstract unsafe class NativeVmTest : CheckedTest
{
    public override void Dispose()
    {
        // The in-process runtime is Windows only: elsewhere the tests skip, and nothing of it is touched.
        if (OperatingSystem.IsWindows())
        {
            NativeRuntime.Output = null;
            NativeRuntime.StressGc = false;
        }
        base.Dispose();
    }

    /// <summary>Prints a float's bits (as f64), or -1 for a NaN (whose sign and payload are the machine's).</summary>
    internal static void ShowBits(FunctionBuilder f, Operand value)
    {
        int asDouble = f.Temp(IrType.F64), isNan = f.Temp(IrType.Bool);
        int nan = f.NewBlock(), number = f.NewBlock(), next = f.NewBlock();
        f.Assign(asDouble, Rvalue.Cast(value, IrType.F64)).Assign(isNan, Rvalue.Binary(BinaryOp.Ne, Copy(asDouble), Copy(asDouble)));
        f.If(Copy(isNan), nan, number);
        f.At(nan);
        WasmTests.Print(f, "print.i64", new UseRvalue(Int(-1, IrType.I64)));
        f.Goto(next);
        f.At(number);
        WasmVmTest.Show(f, Copy(asDouble), IrType.F64);
        f.Goto(next);
        f.At(next);
    }

    /// <summary>
    /// Prints a value of any numeric type: an integer of up to 64 bits or a bool as a number, a wide integer as its 64-bit
    /// limbs (lowest first), a float as its bits once converted to f64.
    /// </summary>
    internal static void ShowAny(FunctionBuilder f, Operand value, IrType type)
    {
        if (type.IsFloat)
        {
            ShowBits(f, value);
            return;
        }
        if (type is PrimitiveType { IsInteger: true } && type.BitWidth > 64)
        {
            int whole = f.Temp(type);
            f.Assign(whole, value);
            for (int shift = 0; shift < type.BitWidth; shift += 64)
            {
                int shifted = f.Temp(type), limb = f.Temp(IrType.U64);
                f.Assign(shifted, Rvalue.Binary(BinaryOp.Shr, Copy(whole), Int(shift, type))).Assign(limb, Rvalue.Cast(Copy(shifted), IrType.U64));
                WasmVmTest.Show(f, Copy(limb), IrType.U64);
            }
            return;
        }
        WasmVmTest.Show(f, value, type);
    }

    private static CompilationOptions Options(GcConfig? gc) => new() { Gc = gc ?? GcConfig.Default, BorrowCheck = BorrowCheckMode.Off };

    /// <summary>The module compiled by the direct x86-64 back end.</summary>
    internal static X64Program X64(IrModule module, GcConfig? gc = null)
    {
        var result = X64Backend.Compile(module, new X64Options { Compilation = Options(gc) });
        if (!result.Success)
            throw new InvalidOperationException(result.ToString());
        return result.Program!;
    }

    /// <summary>The module compiled by LLVM.</summary>
    internal static LlvmProgram Llvm(IrModule module, GcConfig? gc = null, int optimize = 2)
    {
        var result = LlvmBackend.Compile(module, new LlvmOptions { Compilation = Options(gc), OptimizationLevel = optimize });
        if (!result.Success)
            throw new InvalidOperationException(result.ToString());
        return result.Program!;
    }

    /// <summary>What <c>main</c> prints from the x86-64 back end's code (the runtime's counters are left for the caller to read).</summary>
    internal static string RunX64(IrModule module, GcConfig? gc = null, bool stress = false)
    {
        InProcess.RequireWindows();
        NativeRuntime.Reset();
        using var image = X64(module, gc).Load();
        return Run(image.Address("main"), stress);
    }

    /// <summary>What <c>main</c> prints from LLVM's code, run by its JIT.</summary>
    internal static string RunLlvm(IrModule module, GcConfig? gc = null, int optimize = 2, bool stress = false)
    {
        InProcess.RequireWindows();
        NativeRuntime.Reset();
        using var program = Llvm(module, gc, optimize);
        using var jit = program.Jit();
        return Run(jit.Address("main"), stress);
    }

    private static string Run(nint main, bool stress)
    {
        var output = new StringWriter();
        NativeRuntime.Output = output;
        NativeRuntime.StressGc = stress;
        try
        {
            ((delegate* unmanaged<void>)main)();
        }
        finally
        {
            NativeRuntime.StressGc = false;
            NativeRuntime.Output = null;
        }
        return output.ToString();
    }

    /// <summary>
    /// <c>main</c> prints the same lines under the VM, from the x86-64 back end and from LLVM (optimized and not; left out
    /// with <paramref name="llvm"/> false), with no runtime error; the lines.
    /// </summary>
    protected string[] Same(string name, IrModule module, GcConfig? gc = null, bool stress = false, IReadOnlyList<string>? labels = null, bool llvm = true)
    {
        InProcess.RequireWindows();
        var expected = WasmTests.Lines(WasmVmTest.Vm(module, gc));
        var x64 = WasmTests.Lines(RunX64(module, gc, stress));
        Check($"{name}: x64 prints what the VM prints", x64.SequenceEqual(expected), Difference(x64, expected, labels));
        Check($"{name}: x64 leaves no runtime error", NativeRuntime.Errors == 0, $"errors {NativeRuntime.Errors}");
        foreach (int level in llvm ? new[] { 0, 2 } : [])
        {
            var jit = WasmTests.Lines(RunLlvm(module, gc, level, stress));
            Check($"{name}: LLVM -O{level} prints what the VM prints", jit.SequenceEqual(expected), Difference(jit, expected, labels));
            Check($"{name}: LLVM -O{level} leaves no runtime error", NativeRuntime.Errors == 0, $"errors {NativeRuntime.Errors}");
        }
        return expected;
    }

    /// <summary>How two outputs differ: the first lines that do, each named by its label (what was printed there) when there are labels.</summary>
    internal static string Difference(string[] got, string[] want, IReadOnlyList<string>? labels)
    {
        if (labels is null || got.Length != want.Length)
            return WasmVmTest.Difference(got, want);
        var wrong = Enumerable.Range(0, got.Length).Where(i => got[i] != want[i]).ToList();
        return $"{wrong.Count} of {got.Length} lines differ: " + string.Join("; ", wrong.Take(MaxShown).Select(i => $"{(i < labels.Count ? labels[i] : i.ToString())}: got {got[i]}, the VM {want[i]}"));
    }

    /// <summary>How many differing lines a failed comparison names.</summary>
    internal static int MaxShown { get; set; } = 8;

    /// <summary>The labels of what <see cref="ShowAny"/> prints for a value of <paramref name="type"/>: one line, or one per limb.</summary>
    internal static void Label(List<string> labels, string text, IrType type)
    {
        int lines = type is PrimitiveType { IsInteger: true } && type.BitWidth > 64 ? type.BitWidth.Value / 64 : 1;
        for (int i = 0; i < lines; i++)
            labels.Add(lines == 1 ? text : $"{text} limb {i}");
    }
}

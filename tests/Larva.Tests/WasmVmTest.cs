using System.Numerics;
using Larva.IR;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// A test of the WebAssembly back end against the interpreter: a program's <c>main</c> prints its results, and the module
/// run by Node (see <see cref="WasmTests.Node"/>) must print what the VM prints.
/// </summary>
public abstract class WasmVmTest : CheckedTest
{
    /// <summary>Ends the current block with a call and carries on in a new one.</summary>
    internal static void Invoke(FunctionBuilder f, int function, Operand[] arguments, Place destination, params CatchClause[] handlers)
    {
        int next = f.NewBlock();
        f.Call(function, [], arguments, destination, next, handlers);
        f.At(next);
    }

    /// <summary>The edges of an integer type: 0, 1, 2, its limits and the values next to them.</summary>
    internal static BigInteger[] Edges(IrType type)
    {
        int bits = type.BitWidth!.Value;
        var max = type.IsSigned ? BigInteger.Pow(2, bits - 1) - 1 : BigInteger.Pow(2, bits) - 1;
        var min = type.IsSigned ? -BigInteger.Pow(2, bits - 1) : BigInteger.Zero;
        return type.IsSigned ? [0, 1, 2, -1, -2, max, max - 1, min, min + 1] : [0, 1, 2, max, max - 1, max / 2, max / 2 + 1];
    }

    /// <summary>A value wrapped to an integer type's range.</summary>
    internal static BigInteger Wrap(BigInteger value, IrType type)
    {
        int bits = type.BitWidth!.Value;
        value &= BigInteger.Pow(2, bits) - 1;
        return type.IsSigned && value >= BigInteger.Pow(2, bits - 1) ? value - BigInteger.Pow(2, bits) : value;
    }

    /// <summary>Prints a value on its own line: an integer or a bool as a number, a float as its bits.</summary>
    internal static void Show(FunctionBuilder f, Operand value, IrType type)
    {
        if (type == IrType.F64 || type == IrType.F32)
        {
            int bits = f.Temp(IrType.I64);
            int asDouble = f.Temp(IrType.F64);
            f.Assign(asDouble, Rvalue.Cast(value, IrType.F64)).Assign(bits, new IntrinsicRvalue("f64.bits", [Copy(asDouble)]));
            WasmTests.Print(f, "print.i64", new UseRvalue(Copy(bits)));
            return;
        }
        bool unsigned = type is PrimitiveType { IsInteger: true } && !type.IsSigned;
        WasmTests.Print(f, unsigned ? "print.u64" : "print.i64", Rvalue.Cast(value, unsigned ? IrType.U64 : IrType.I64));
    }

    /// <summary>Prints a float as text (15 digits; "nan" for any NaN).</summary>
    internal static void ShowFloat(FunctionBuilder f, Operand value, IrType type) => WasmTests.Print(f, "print.f64", Rvalue.Cast(value, IrType.F64));

    /// <summary>What the VM prints running <c>main</c>.</summary>
    internal static string Vm(IrModule module, GcConfig? gc = null, string[]? arguments = null)
    {
        var options = new CompilationOptions { Gc = gc ?? GcConfig.Default, BorrowCheck = BorrowCheckMode.Off };
        var result = Compiler.Compile(module, options);
        if (!result.Success)
            throw new InvalidOperationException(string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
        var output = new StringWriter();
        new Interpreter(result.Il!, options: new InterpreterOptions { Output = output, Arguments = arguments ?? [] }).Run("main");
        return output.ToString();
    }

    /// <summary>The module runs under Node and prints what the VM prints; the lines.</summary>
    protected string[] Same(string name, IrModule module, GcConfig? gc = null, params string[] arguments)
    {
        var expected = WasmTests.Lines(Vm(module, gc, arguments));
        var (exit, output, errors) = Node(module, gc, arguments);
        Check($"{name}: the module is valid and runs", exit == 0, $"exit {exit}: {errors}");
        var lines = WasmTests.Lines(output);
        Check($"{name}: prints what the VM prints", lines.SequenceEqual(expected), Difference(lines, expected));
        return lines;
    }

    /// <summary>The module panics under Node (exit code 101, <paramref name="message"/>) after printing <paramref name="before"/>, where the VM fails too.</summary>
    protected void Panics(string name, IrModule module, string message, string[] before, GcConfig? gc = null, string? vmMessage = null)
    {
        string? vm = null;
        try { Vm(module, gc); }
        catch (VmException e) { vm = e.Message; }
        Check($"{name}: the VM fails", vm is not null && vm.Contains(vmMessage ?? message), vm ?? "it ran");
        var (exit, output, errors) = Node(module, gc);
        Check($"{name}: exit code 101 and `larva panic: {message}`", exit == 101 && errors.Contains("larva panic: " + message), $"exit {exit}: {errors}");
        Check($"{name}: what came before was printed", WasmTests.Lines(output).SequenceEqual(before), output);
    }

    /// <summary>As <see cref="WasmTests.Node"/>, reading what Node writes as the UTF-8 it is (texts beyond ASCII).</summary>
    internal static (int Exit, string Output, string Errors) Node(IrModule module, GcConfig? gc = null, params string[] arguments)
    {
        var program = WasmTests.Compile(module, gc);
        string js = program.Write(Path.Combine(TestEnvironment.TempFolder("wasm"), module.Name + ".wasm"))[1];
        var start = new System.Diagnostics.ProcessStartInfo("node")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        start.ArgumentList.Add(js);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        System.Diagnostics.Process process;
        try { process = System.Diagnostics.Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception) { Assert.Skip("node is not installed"); return default; }
        using (process)
        {
            var errors = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(120_000))
                process.Kill();
            return (process.ExitCode, output, errors.Result);
        }
    }

    internal static string Difference(string[] got, string[] want)
    {
        if (got.Length != want.Length)
            return $"{got.Length} lines, the VM {want.Length}";
        var wrong = Enumerable.Range(0, got.Length).Where(i => got[i] != want[i]).ToList();
        return wrong.Count == 0 ? "" : $"{wrong.Count} of {got.Length} lines differ; first at {wrong[0]}: got {got[wrong[0]]}, the VM {want[wrong[0]]}";
    }
}

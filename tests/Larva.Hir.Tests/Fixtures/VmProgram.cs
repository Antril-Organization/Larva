using Larva.Hir.Lowering;
using Larva.Runtime.Vm;

namespace Larva.Hir.Tests;

/// <summary>A HIR assembly lowered and built for the LVM, to run its functions by name (the portable back end: no JIT).</summary>
internal sealed class VmProgram
{
    public LoweringResult Lowered { get; }
    public Interpreter? Interpreter { get; }

    /// <summary>Why it did not lower or build ("" when it did).</summary>
    public string Problems { get; }

    public VmProgram(HirAssembly assembly, LoweringOptions? options = null)
    {
        Lowered = HirLowerer.Lower(assembly, options ?? LoweringOptions.Default);
        if (!Lowered.Success)
        {
            Problems = "lowering: " + string.Join("; ", Lowered.Errors);
            return;
        }
        var vm = Larva.IR.Compiler.Compile(Lowered.Module!);
        if (vm.Il is null)
        {
            Problems = "IR: " + string.Join("; ", vm.TypeErrors.Concat<object>(vm.Diagnostics).Take(6));
            return;
        }
        Problems = "";
        Interpreter = new Interpreter(vm.Il);
    }

    /// <summary>The function's result, or the exception it ended with as text (<c>TypeName: message</c>).</summary>
    public object? Run(string function, params object[] arguments)
    {
        try
        {
            return Interpreter!.Run(function, arguments);
        }
        catch (Exception e)
        {
            return e.GetType().Name + ": " + e.Message;
        }
    }

    /// <summary>The messages of lowering <paramref name="assembly"/> (each as its <c>ToString</c>).</summary>
    public static List<string> Errors(HirAssembly assembly, LoweringOptions? options = null) =>
        [.. HirLowerer.Lower(assembly, options ?? LoweringOptions.Default).Errors.Select(e => e.ToString())];
}

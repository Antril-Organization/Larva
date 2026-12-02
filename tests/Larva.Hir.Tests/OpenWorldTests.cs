using Larva.Hir.Lowering;
using Larva.IR;
using Larva.Runtime.Vm;
using static Larva.Hir.Tests.E;

namespace Larva.Hir.Tests;

/// <summary>
/// Lowering for an open world (a program that loads plugins with Assembly.Load, and the plugins): the statics of the
/// libraries' types are shared by name (GlobalDef.Shared, each in a cell behind an exported slot), the program's own are
/// not; a type test whose range fails asks the runtime about a loaded class (<c>class.is</c>); a plugin runs only its own
/// types' static constructors. Without it nothing changes, and either way the program runs the same.
/// </summary>
public sealed class OpenWorldTests : CheckedTest
{
    [Fact]
    public void Open_world_shares_the_libraries_statics_and_asks_the_runtime_about_loaded_classes()
    {
        var closed = HirLowerer.Lower(Program().Assembly, new LoweringOptions { StaticConstructorsFromEntry = true });
        var open = HirLowerer.Lower(Program().Assembly, new LoweringOptions { StaticConstructorsFromEntry = true, OpenWorld = true });
        Check("the program lowers closed", closed.Success, string.Join("; ", closed.Errors));
        Check("the program lowers open", open.Success, string.Join("; ", open.Errors));
        Require();
        Check("closed: no static is shared", closed.Module!.Globals.All(g => g.Shared is null));
        var shared = open.Module!.Globals.Where(g => g.Shared is not null).Select(g => g.Shared!).ToList();
        Check("open: the library's statics are shared by their names", shared.Contains("Lib.Base.last") && shared.Contains("Lib.Base.count"), string.Join(", ", shared));
        Check("open: the program's own static is not", !shared.Any(s => s.Contains("Program.", StringComparison.Ordinal)), string.Join(", ", shared));
        Check("a shared static lives in a cell (what plugins' slots point to)", open.Module.Globals.Where(g => g.Shared is not null).All(g => g.InCell(open.Module)));
        Check("the cell's slot has a portable symbol", GlobalDef.SharedSymbol("Lib.Base.last", 8).StartsWith("larva.shared.8.", StringComparison.Ordinal)
            && GlobalDef.SharedSymbol("Lib.Base.last", 8) == GlobalDef.SharedSymbol("Lib.Base.last", 8) && GlobalDef.SharedSymbol("Lib.Base.last", 8) != GlobalDef.SharedSymbol("Lib.Base.count", 8));
        bool Asks(LoweringResult lowered) => lowered.Module!.Functions.Any(f => f.Blocks.Any(b => b.Statements.Any(s => s is AssignStatement { Value: IntrinsicRvalue { Name: "class.is" } })));
        Check("open: a type test asks the runtime when its range fails", Asks(open));
        Check("closed: it does not", !Asks(closed));

        object? Run(LoweringResult lowered)
        {
            var vm = Larva.IR.Compiler.Compile(lowered.Module!);
            Check("the IR passes the type and borrow checks", vm.Il is not null, string.Join("; ", vm.TypeErrors.Concat<object>(vm.Diagnostics).Take(6)));
            return vm.Il is null ? null : new Interpreter(vm.Il).Run("App.Program.Main");
        }
        Check("Main() = 111 closed", Equals(Run(closed), 111L), $"{Run(closed)}");
        Check("Main() = 111 open (the interpreter loads nothing: ranges alone)", Equals(Run(open), 111L), $"{Run(open)}");

        // A plugin: its own types' static constructors only (the program that loads it ran the library's).
        var plugin = Program();
        var asPlugin = HirLowerer.Lower(plugin.Assembly, new LoweringOptions { StaticConstructorsFromEntry = true, OpenWorld = true, Plugin = true });
        Check("the program lowers as a plugin", asPlugin.Success, string.Join("; ", asPlugin.Errors));
        Require();
        var init = asPlugin.Module!.Functions.FirstOrDefault(f => f.Name == HirLowerer.StaticInitName);
        var called = init?.Blocks.Select(b => b.Terminator).OfType<CallTerminator>().Select(c => asPlugin.Module.Functions[c.Function].Name).ToList() ?? [];
        Check("a plugin runs its own static constructor, not the library's", called.Any(n => n.StartsWith("App.Program", StringComparison.Ordinal)) && !called.Any(n => n.StartsWith("Lib.", StringComparison.Ordinal)),
            string.Join(", ", called));
    }

    /// <summary>
    /// A library (assembly Lib): class Base { static i32 count; static Base? last; static ctor: count = 100; } and
    /// class Derived : Base. The program (assembly App): static class Program { static i32 runs; static ctor: runs = 1;
    /// Main() { Base b = new Derived(); return Base.count + (b is Derived ? 10 : 0) + runs; } } → 111.
    /// </summary>
    private static HirProgram Program()
    {
        var p = new HirProgram("Lib");
        var (baseType, baseDef) = p.Type("Base", TypeKind.Class);
        var baseNew = HirProgram.Method(baseType, baseDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
        new MethodBuilder(baseDef.Methods[^1]).Do().Done();
        var count = HirProgram.Field(baseType, baseDef, "count", HirProgram.I, FieldFlags.Static);
        HirProgram.Field(baseType, baseDef, "last", new NullableType(HirProgram.T(baseType)), FieldFlags.Static);
        HirProgram.Method(baseType, baseDef, ".cctor", HirType.Void, MethodFlags.Static, MethodKind.StaticConstructor);
        new MethodBuilder(baseDef.Methods[^1]).Do(S(Set(F(null, count, HirProgram.I), Int(100)))).Done();
        var (derived, derivedDef) = p.Type("Derived", TypeKind.Class, baseType);
        var derivedNew = HirProgram.Method(derived, derivedDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
        new MethodBuilder(derivedDef.Methods[^1]).Do(S(new CallExpr(This(HirProgram.T(derived)), baseNew, [], [], HirType.Void) { NonVirtual = true })).Done();
        int libTypes = p.Assembly.Types.Count;

        var (prog, progDef) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        progDef.Namespace = "App";
        var runs = HirProgram.Field(prog, progDef, "runs", HirProgram.I, FieldFlags.Static);
        HirProgram.Method(prog, progDef, ".cctor", HirType.Void, MethodFlags.Static, MethodKind.StaticConstructor);
        new MethodBuilder(progDef.Methods[^1]).Do(S(Set(F(null, runs, HirProgram.I), Int(1)))).Done();
        var main = HirProgram.Method(prog, progDef, "Main", HirProgram.I, MethodFlags.Static);
        {
            var m = new MethodBuilder(progDef.Methods[^1]);
            var b = m.Local("b", HirProgram.T(baseType));
            m.Do(Let(b, new ConvertExpr(New(HirProgram.T(derived), derivedNew), ConversionKind.Upcast, HirProgram.T(baseType))),
                Ret(Add(Add(F(null, count, HirProgram.I), new ConditionalExpr(Is(b, HirProgram.T(derived)), Int(10), Int(0), HirProgram.I)), F(null, runs, HirProgram.I)))).Done();
        }
        p.Assembly.EntryPoint = main;
        p.Assembly.Origins.Add(new HirOrigin("Lib", 0, libTypes));
        p.Assembly.Origins.Add(new HirOrigin("App", libTypes, p.Assembly.Types.Count - libTypes));
        p.Assembly.Name = "App"; // linked, an assembly is named after the program
        return p;
    }
}

using Larva.Hir.Lowering;
using static Larva.Hir.Tests.E;

namespace Larva.Hir.Tests;

/// <summary>
/// A program's <c>Main</c> made into what an executable starts (<see cref="ProgramEntry.Prepare"/>): which entries are
/// programs, the <c>$Main</c> that reads the command line, installs the project's collector and reports an exception
/// nothing caught, and each reason it cannot be made.
/// </summary>
public sealed class ProgramEntryTests : CheckedTest
{
    private sealed class World
    {
        public readonly HirProgram P = new("App");
        public readonly TypeToken Prog;
        public readonly TypeDef ProgDef;
        public MemberToken Seen;

        public World()
        {
            (Prog, ProgDef) = P.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
            Seen = HirProgram.Field(Prog, ProgDef, "Seen", I, FieldFlags.Static);
            // Probe() => Seen
            HirProgram.Method(Prog, ProgDef, "Probe", I, MethodFlags.Static);
            new MethodBuilder(ProgDef.Methods[^1]).Do(Ret(F(null, Seen, I))).Done();
        }

        public (TypeToken Token, TypeDef Def) Type(string ns, string name, TypeKind kind, TypeFlags flags = TypeFlags.None)
        {
            var def = new TypeDef { Namespace = ns, Name = name, Kind = kind, Flags = flags };
            return (P.Assembly.Add(def), def);
        }

        public MemberToken Main(HirType result, Stmt[] body, params Parameter[] parameters)
        {
            var main = HirProgram.Method(Prog, ProgDef, "Main", result, MethodFlags.Static, MethodKind.Normal, parameters);
            ProgDef.Methods[^1].Location = new SourceLocation(0, 4, 1);
            new MethodBuilder(ProgDef.Methods[^1]).Do(body).Done();
            return main;
        }

        /// <summary>class System.Exception { }, and static class System.Fail { static Unhandled(Exception e) { Seen += 100; } }</summary>
        public (HirType Exception, MemberToken Unhandled) Reporter()
        {
            var (exception, _) = Type("System", "Exception", TypeKind.Class);
            var (fail, failDef) = Type("System", "Fail", TypeKind.Class, TypeFlags.Static | TypeFlags.Abstract);
            var unhandled = HirProgram.Method(fail, failDef, "Unhandled", HirType.Void, MethodFlags.Static, MethodKind.Normal, HirProgram.P("e", HirProgram.T(exception)));
            new MethodBuilder(failDef.Methods[^1]).Do(S(AddTo(F(null, Seen, I), Int(100)))).Done();
            return (HirProgram.T(exception), unhandled);
        }

        /// <summary>interface System.Runtime.IGarbageCollector { }, and static class System.Runtime.GC { static Install(IGarbageCollector c) { Seen += 10; } }</summary>
        public (TypeToken Interface, MemberToken Install) Collectors()
        {
            var (collector, _) = Type("System.Runtime", "IGarbageCollector", TypeKind.Interface);
            var (gc, gcDef) = Type("System.Runtime", "GC", TypeKind.Class, TypeFlags.Static | TypeFlags.Abstract);
            var install = HirProgram.Method(gc, gcDef, "Install", HirType.Void, MethodFlags.Static, MethodKind.Normal, HirProgram.P("collector", HirProgram.T(collector)));
            new MethodBuilder(gcDef.Methods[^1]).Do(S(AddTo(F(null, Seen, I), Int(10)))).Done();
            return (collector, install);
        }
    }

    private static readonly Stmt[] Returns7 = [Ret(Int(7))];

    [Fact]
    public void A_main_without_parameters_that_returns_nothing_or_an_integer_is_a_program_as_it_is()
    {
        foreach (var (result, body, program) in new (HirType, Stmt[], bool)[]
        {
            (I, Returns7, true), (HirType.Void, [Ret()], true), (HirType.U8, [Ret(Int(1, HirType.U8))], true), (HirType.Of(Primitive.U64), [Ret(Int(1, HirType.Of(Primitive.U64)))], true),
            (Bool, [Ret(True)], false), (HirType.F64, [Ret(new LiteralExpr(FloatConstant.Of(1.0), HirType.F64))], false), (HirType.Of(Primitive.I128), [Ret(Int(1, HirType.Of(Primitive.I128)))], false),
        })
        {
            var w = new World();
            var main = w.Main(result, body);
            int methods = w.ProgDef.Methods.Count;
            var prepared = ProgramEntry.Prepare(w.P.Assembly, main, out string? error);
            Check($"Main() : {Text.HirPrinter.Print(result, w.P.Assembly)} starts as it is; a program: {program}", prepared == (main, program) && error is null && w.ProgDef.Methods.Count == methods, $"{prepared} {error}");
        }
        {
            var w = new World();
            var main = w.Main(I, Returns7, HirProgram.P("n", I), HirProgram.P("scale", HirType.F64));
            Check("Main(i32, f64): its numbers come from the command line, and it is not a program", ProgramEntry.Prepare(w.P.Assembly, main, out string? error) == (main, false) && error is null);
        }
        {
            var w = new World();
            var main = w.Main(I, Returns7, HirProgram.P("grid", new ArrayType(I, 2)));
            Check("Main(i32[,]): not the command line's words either", ProgramEntry.Prepare(w.P.Assembly, main, out string? error) == (main, false) && error is null);
        }
        {
            var w = new World();
            var prepared = ProgramEntry.Prepare(w.P.Assembly, MemberToken.Ref(3), out string? error);
            Check("an entry by reference is left as it is", prepared == (MemberToken.Ref(3), false) && error is null);
        }
    }

    [Fact]
    public void A_program_with_a_reporter_gets_an_entry_that_says_what_nothing_caught()
    {
        var w = new World();
        var (exception, unhandled) = w.Reporter();
        // Main(): Seen += 1; if (Seen == 1) throw new Exception(); return 7;   (the first run throws, the second returns)
        var main = w.Main(I, [S(AddTo(F(null, w.Seen, I), Int(1))), If(Eq(F(null, w.Seen, I), Int(1)), Throw(New(exception, null))), Ret(Int(7))]);
        var prepared = ProgramEntry.Prepare(w.P.Assembly, main, out string? error);
        Check("the entry is a new method of Main's type, and a program", prepared is var (entry, program) && program && entry != main && entry.Type == w.Prog.Index && error is null, $"{prepared} {error}");
        Require();
        var made = w.P.Assembly.Method(prepared!.Value.Entry);
        Check("$Main: private, static, Main's result and place, no parameters", made is { Name: "$Main", Access: Access.Private, IsStatic: true, Parameters.Count: 0 } && made.Result == I && made.Location == new SourceLocation(0, 4, 1));
        Check("its body: try { return Main(); } catch (Exception $uncaught) { Fail.Unhandled($uncaught); throw; }",
            made.Body is { Locals: [{ Name: "$uncaught", Mutable: false } local], Block.Statements: [TryStmt { Finally: null, Body.Statements: [ReturnStmt { Value: CallExpr { Receiver: null, Arguments.Length: 0 } call }],
                Catches: [{ Local: 0, Filter: null, Body.Statements: [ExprStmt { Expression: CallExpr { Arguments: [LocalExpr { Local: 0 }] } report }, ThrowStmt { Value: null }] } clause] }] }
            && local.Type == exception && call.Method == main && clause.Type == exception && report.Method == unhandled, Text.HirPrinter.Print(w.P.Assembly));
        var vm = new VmProgram(w.P.Assembly);
        Check("the program lowers and builds", vm.Problems == "", vm.Problems);
        Require();
        var first = vm.Run("App.Program.$Main");
        Check("an exception nothing catches is reported, then goes on up", first is string && Equals(vm.Run("App.Program.Probe"), 101L), $"{first}; Seen = {vm.Run("App.Program.Probe")}");
        Check("without an exception the entry gives Main's result and reports nothing", Equals(vm.Run("App.Program.$Main"), 7L) && Equals(vm.Run("App.Program.Probe"), 102L), $"Seen = {vm.Run("App.Program.Probe")}");

        // Main() : void with a reporter: the call, then a plain return.
        var v = new World();
        v.Reporter();
        var voidMain = v.Main(HirType.Void, [Ret()]);
        var voidEntry = ProgramEntry.Prepare(v.P.Assembly, voidMain, out _);
        Check("a Main that returns nothing: try { Main(); return; }", voidEntry is var (e, p) && p && v.P.Assembly.Method(e).Body!.Block.Statements is [TryStmt { Body.Statements: [ExprStmt { Expression: CallExpr }, ReturnStmt { Value: null }] }]);

        // A reporter that does not take an exception class is not one.
        var odd = new World();
        var (fail, failDef) = odd.Type("System", "Fail", TypeKind.Class, TypeFlags.Static | TypeFlags.Abstract);
        HirProgram.Method(fail, failDef, "Unhandled", HirType.Void, MethodFlags.Static, MethodKind.Normal, HirProgram.P("code", I));
        new MethodBuilder(failDef.Methods[^1]).Do().Done();
        var oddMain = odd.Main(I, Returns7);
        Check("Fail.Unhandled(i32) reports no exceptions: Main starts as it is", ProgramEntry.Prepare(odd.P.Assembly, oddMain, out _) == (oddMain, true));
    }

    /// <summary>System.String, System.Collections.List&lt;T&gt; (with or without ToArray) and System.Environment.GetCommandLineArgs() of <paramref name="element"/>.</summary>
    private static (HirType Str, MemberToken GetArgs, MemberToken? ToArray) CommandLine(World w, bool toArray = true, Func<HirType, HirType>? element = null, bool generic = true)
    {
        var (str, _) = w.Type("System", "String", TypeKind.Class);
        var Str = HirProgram.T(str);
        var (list, listDef) = w.Type("System.Collections", "List", TypeKind.Class);
        var T = new GenericParamType(GenericOwner.Type, 0);
        if (generic)
            listDef.Generics.Add(new GenericParam("T"));
        // A static ToArray and one with a parameter come first: neither is the one that is called.
        HirProgram.Method(list, listDef, "ToArray", new ArrayType(T), MethodFlags.Static);
        new MethodBuilder(listDef.Methods[^1]).Do(Ret(Null(new ArrayType(T)))).Done();
        HirProgram.Method(list, listDef, "ToArray", new ArrayType(T), MethodFlags.None, MethodKind.Normal, HirProgram.P("from", I));
        new MethodBuilder(listDef.Methods[^1]).Do(Ret(Null(new ArrayType(T)))).Done();
        MemberToken? convert = null;
        if (toArray)
        {
            convert = HirProgram.Method(list, listDef, "ToArray", new ArrayType(T), MethodFlags.None);
            new MethodBuilder(listDef.Methods[^1]).Do(Ret(Null(new ArrayType(T)))).Done();
        }
        var (environment, environmentDef) = w.Type("System", "Environment", TypeKind.Class, TypeFlags.Static | TypeFlags.Abstract);
        var listOf = generic ? HirType.Named(list, (element ?? (s => s))(Str)) : HirType.Named(list);
        var getArgs = HirProgram.Method(environment, environmentDef, "GetCommandLineArgs", listOf, MethodFlags.Static);
        new MethodBuilder(environmentDef.Methods[^1]).Do(Ret(Null(listOf))).Done();
        return (Str, getArgs, convert);
    }

    [Fact]
    public void A_main_that_takes_the_command_line_gets_an_entry_that_reads_it()
    {
        var w = new World();
        var (str, getArgs, toArray) = CommandLine(w);
        var main = w.Main(HirType.Void, [Ret()], HirProgram.P("args", new ArrayType(str)));
        var prepared = ProgramEntry.Prepare(w.P.Assembly, main, out string? error);
        Check("the entry is $Main, and a program", prepared is var (entry, program) && program && error is null && w.P.Assembly.Method(entry).Name == "$Main", $"{prepared} {error}");
        Require();
        var body = w.P.Assembly.Method(prepared!.Value.Entry).Body!;
        Check("its body: Main(Environment.GetCommandLineArgs().ToArray()); return;", body is { Locals.Length: 0, Block.Statements: [ExprStmt { Expression: CallExpr { Arguments: [CallExpr { Receiver: CallExpr { Receiver: null } read } words] } call }, ReturnStmt { Value: null }] }
            && call.Method == main && read.Method == getArgs && words.Method == toArray && words.TypeArguments.SequenceEqual([str]) && words.Type == new ArrayType(str), Text.HirPrinter.Print(w.P.Assembly));
        Check("the program with its entry lowers", HirLowerer.Lower(w.P.Assembly).Success, string.Join("; ", HirLowerer.Lower(w.P.Assembly).Errors));

        void Refused(string what, Action<World> libraries, string expected)
        {
            var x = new World();
            var words = HirProgram.T(x.Type("App", "Word", TypeKind.Class).Token);
            libraries(x);
            var entry = x.Main(I, Returns7, HirProgram.P("args", new ArrayType(words)));
            int methods = x.ProgDef.Methods.Count;
            var result = ProgramEntry.Prepare(x.P.Assembly, entry, out string? why);
            Check($"{what}: {expected}", result is null && why == expected && x.ProgDef.Methods.Count == methods, $"{result} {why}");
        }
        const string notText = "App.Program.Main: a program's command line is an array of text (System.Core's Environment.GetCommandLineArgs)";
        Refused("no System.Environment", _ => { }, notText);
        Refused("an array of something that is not what the command line gives", x => CommandLine(x), notText);
        Refused("GetCommandLineArgs that gives a list without type arguments", x => CommandLine(x, generic: false), notText);
        {
            var x = new World();
            var (text, _, _) = CommandLine(x, toArray: false);
            var textMain = x.Main(I, Returns7, HirProgram.P("args", new ArrayType(text)));
            Check("a list without ToArray()", ProgramEntry.Prepare(x.P.Assembly, textMain, out string? why) is null && why == "System.Core has no List<T>.ToArray()", why);
        }
        {
            var x = new World();
            var (environment, environmentDef) = x.Type("System", "Environment", TypeKind.Class);
            HirProgram.Method(environment, environmentDef, "GetCommandLineArgs", I, MethodFlags.Static);
            new MethodBuilder(environmentDef.Methods[^1]).Do(Ret(Int(0))).Done();
            var numberMain = x.Main(I, Returns7, HirProgram.P("args", new ArrayType(I)));
            Check("GetCommandLineArgs that gives a number", ProgramEntry.Prepare(x.P.Assembly, numberMain, out string? why) is null && why == notText, why);
        }
    }

    [Fact]
    public void A_program_with_its_own_collector_installs_it_first()
    {
        var w = new World();
        var (gcInterface, install) = w.Collectors();
        // class App.Base : IGarbageCollector { }   class App.Collector : Base { new() { Seen += 1; } }  (implements through its base)
        var (baseType, baseDef) = w.P.Type("Base", TypeKind.Class);
        baseDef.Interfaces.Add(HirProgram.T(gcInterface));
        var (collector, collectorDef) = w.P.Type("Collector", TypeKind.Class, baseType);
        HirProgram.Method(collector, collectorDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor, HirProgram.P("size", I));
        new MethodBuilder(collectorDef.Methods[^1]).Do().Done();
        var collectorNew = HirProgram.Method(collector, collectorDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
        new MethodBuilder(collectorDef.Methods[^1]).Do(S(AddTo(F(null, w.Seen, I), Int(1)))).Done();
        // Main() => Seen * 1000 + 7: what the collector's constructor and Install left when Main starts.
        var main = w.Main(I, [Ret(Add(Mul(F(null, w.Seen, I), Int(1000)), Int(7)))]);
        var prepared = ProgramEntry.Prepare(w.P.Assembly, main, out string? error, "App.Collector");
        Check("the entry is $Main, and a program", prepared is var (entry, program) && program && error is null && w.P.Assembly.Method(entry).Name == "$Main", $"{prepared} {error}");
        Require();
        var body = w.P.Assembly.Method(prepared!.Value.Entry).Body!.Block.Statements;
        Check("its body: GC.Install(new Collector()); return Main();", body is [ExprStmt { Expression: CallExpr { Receiver: null, Arguments: [ConvertExpr { Kind: ConversionKind.Upcast, Value: NewExpr { Arguments.Length: 0 } made } asInterface] } installed }, ReturnStmt { Value: CallExpr call }]
            && installed.Method == install && made.Constructor == collectorNew && made.Type == HirProgram.T(collector) && asInterface.Type == HirProgram.T(gcInterface) && call.Method == main, Text.HirPrinter.Print(w.P.Assembly));
        var vm = new VmProgram(w.P.Assembly);
        Check("the program lowers and builds", vm.Problems == "", vm.Problems);
        Require();
        Check("$Main() = 11007: the collector is made and installed before Main runs", Equals(vm.Run("App.Program.$Main"), 11007L), $"{vm.Run("App.Program.$Main")}");

        // A collector without constructors is made as it is.
        var plain = new World();
        var (plainInterface, _) = plain.Collectors();
        var (bare, bareDef) = plain.P.Type("Bare", TypeKind.Class);
        bareDef.Interfaces.Add(HirProgram.T(plainInterface));
        var plainMain = plain.Main(HirType.Void, [Ret()]);
        var plainEntry = ProgramEntry.Prepare(plain.P.Assembly, plainMain, out _, "App.Bare");
        Check("a collector class without constructors is made without one", plainEntry is var (e, p) && p
            && plain.P.Assembly.Method(e).Body!.Block.Statements is [ExprStmt { Expression: CallExpr { Arguments: [ConvertExpr { Value: NewExpr { Constructor: null } }] } }, ExprStmt, ReturnStmt]);

        void Refused(string what, string collectorName, string expected, bool libraries = true, Action<World, TypeToken>? more = null, Parameter[]? parameters = null)
        {
            var x = new World();
            var gc = libraries ? x.Collectors().Interface : default;
            more?.Invoke(x, gc);
            var entry = x.Main(I, Returns7, parameters ?? []);
            int methods = x.ProgDef.Methods.Count;
            var result = ProgramEntry.Prepare(x.P.Assembly, entry, out string? why, collectorName);
            Check($"{what}: {expected}", result is null && why == expected && x.ProgDef.Methods.Count == methods, $"{result} {why}");
        }
        void Good(World x, TypeToken gc, string name = "Collector", TypeKind kind = TypeKind.Class, TypeFlags flags = TypeFlags.None, bool implements = true, bool generic = false, bool onlyWithParameters = false)
        {
            var (type, def) = x.P.Type(name, kind, flags: flags);
            if (implements)
                def.Interfaces.Add(HirProgram.T(gc));
            if (generic)
                def.Generics.Add(new GenericParam("T"));
            if (onlyWithParameters)
            {
                HirProgram.Method(type, def, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor, HirProgram.P("size", I));
                new MethodBuilder(def.Methods[^1]).Do().Done();
            }
        }
        const string notOne = "gc.collector: `App.Collector` is not a class that implements System.Runtime.IGarbageCollector";
        Refused("a core library without GC.Install", "App.Collector", "gc: custom: System.Core has no GC.Install (a System.Core older than this larva)", libraries: false);
        Refused("GC.Install without the collector's interface", "App.Collector", "gc: custom: System.Core has no GC.Install (a System.Core older than this larva)", libraries: false, more: (x, _) =>
        {
            var (gc, gcDef) = x.Type("System.Runtime", "GC", TypeKind.Class, TypeFlags.Static | TypeFlags.Abstract);
            HirProgram.Method(gc, gcDef, "Install", HirType.Void, MethodFlags.Static, MethodKind.Normal, HirProgram.P("collector", I));
            new MethodBuilder(gcDef.Methods[^1]).Do().Done();
        });
        Refused("a collector class the program does not have", "App.Missing", "gc.collector: no class `App.Missing` (Namespace.Class)");
        Refused("a collector named without its namespace", "Collector", "gc.collector: no class `Collector` (Namespace.Class)", more: (x, gc) => Good(x, gc));
        Refused("a collector that does not implement the interface", "App.Collector", notOne, more: (x, gc) => Good(x, gc, implements: false));
        Refused("a collector that is a struct", "App.Collector", notOne, more: (x, gc) => Good(x, gc, kind: TypeKind.Struct));
        Refused("a collector that is abstract", "App.Collector", notOne, more: (x, gc) => Good(x, gc, flags: TypeFlags.Abstract));
        Refused("a collector that is static", "App.Collector", notOne, more: (x, gc) => Good(x, gc, flags: TypeFlags.Static));
        Refused("a collector with type parameters", "App.Collector", notOne, more: (x, gc) => Good(x, gc, generic: true));
        Refused("a collector whose constructors all take parameters", "App.Collector", "gc.collector: `App.Collector` needs a constructor without parameters", more: (x, gc) => Good(x, gc, onlyWithParameters: true));
        Refused("a Main that takes numbers, in a program with its own collector", "App.Collector",
            "gc.collector: App.Program.Main takes numbers from the command line; a program with its own collector has a Main without them", more: (x, gc) => Good(x, gc), parameters: [HirProgram.P("n", I)]);
    }
}

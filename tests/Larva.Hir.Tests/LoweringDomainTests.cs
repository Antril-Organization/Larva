using Larva.Hir.Lowering;
using Larva.IR;
using static Larva.Hir.Tests.E;

namespace Larva.Hir.Tests;

/// <summary>
/// What lowering refuses around the edges of a program: members of a library built for another GC (its own domain:
/// only static functions over numbers cross), resumable bodies (<c>yield</c>, <c>await</c>) where they cannot be, and
/// values boxed or passed to C without the core library's classes for it.
/// </summary>
public sealed class LoweringDomainTests : CheckedTest
{
    private const string Crosses = "Between domains cross only static functions over numbers, bools and `u8*` packets: pack strings and bytes with System.Runtime.Exchange";

    /// <summary>
    /// Assembly Lib: <c>class Counter { i32 Value; new(); Twice(); static Add(i32, i32); static Peek(u8*); static Pick&lt;T&gt;(T);
    /// static Make() : Counter; static Take(Counter); static Each(i32[]) }</c>; assembly App: <c>static class Program</c> with a
    /// method per body of <paramref name="bodies"/> (each given the library's members by name).
    /// </summary>
    private static HirAssembly Program(params (string Name, Func<Dictionary<string, MemberToken>, HirType, MethodBuilder, Stmt[]> Body)[] bodies) => Program(false, bodies);

    /// <param name="ownState">Whether the library's methods use its own fields and make its own objects (else they only compute).</param>
    private static HirAssembly Program(bool ownState, params (string Name, Func<Dictionary<string, MemberToken>, HirType, MethodBuilder, Stmt[]> Body)[] bodies)
    {
        var p = new HirProgram("Linked");
        var names = new Dictionary<string, MemberToken>();
        var (counter, def) = p.Type("Counter", TypeKind.Class);
        def.Namespace = "Lib";
        var C = HirProgram.T(counter);
        var bytes = new PointerType(HirType.U8, false);
        var T = new GenericParamType(GenericOwner.Method, 0);
        names["Value"] = HirProgram.Field(counter, def, "Value", I);
        MemberToken Add(string name, HirType result, MethodFlags flags, MethodKind kind, Stmt[] body, params Parameter[] parameters)
        {
            var token = HirProgram.Method(counter, def, name, result, flags, kind, parameters);
            new MethodBuilder(def.Methods[^1]).Do(body).Done();
            return names[name] = token;
        }
        Add(".new", HirType.Void, MethodFlags.None, MethodKind.Constructor, []);
        Add("Twice", I, MethodFlags.None, MethodKind.Normal, [Ret(ownState ? Mul(F(This(C), names["Value"], I), Int(2)) : Int(2))]);
        Add("Add", I, MethodFlags.Static, MethodKind.Normal, [Ret(E.Add(Arg(0), Arg(1)))], HirProgram.P("a", I), HirProgram.P("b", I));
        Add("Peek", I, MethodFlags.Static, MethodKind.Normal, [Ret(Int(0))], HirProgram.P("packet", bytes));
        Add("Pick", T, MethodFlags.Static, MethodKind.Normal, [Ret(Arg(0, T))], HirProgram.P("x", T));
        def.Methods[^1].Generics.Add(new GenericParam("T"));
        Add("Make", C, MethodFlags.Static, MethodKind.Normal, [Ret(ownState ? New(C, names[".new"]) : new DefaultExpr(C))]);
        Add("Take", I, MethodFlags.Static, MethodKind.Normal, [Ret(Int(1))], HirProgram.P("c", C));
        Add("Each", I, MethodFlags.Static, MethodKind.Normal, [Ret(Int(1))], HirProgram.P("items", new ArrayType(I)));

        var (prog, progDef) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        progDef.Namespace = "App";
        foreach (var (name, body) in bodies)
        {
            HirProgram.Method(prog, progDef, name, I, MethodFlags.Static);
            var m = new MethodBuilder(progDef.Methods[^1]);
            m.Do(body(names, C, m)).Done();
        }
        p.Assembly.Origins.Add(new HirOrigin("Lib", 0, 1));
        p.Assembly.Origins.Add(new HirOrigin("App", 1, 1));
        return p.Assembly;
    }

    private static readonly LoweringOptions LibIsExternal = new() { ExternalAssemblies = new HashSet<string> { "Lib" } };

    [Fact]
    public void Only_static_functions_over_numbers_cross_into_a_library_of_another_gc()
    {
        var assembly = Program(
            ("Sum", (lib, C, m) => [Ret(Call(lib["Add"], I, Int(1), Call(lib["Peek"], I, Null(new PointerType(HirType.U8, false)))))]));
        var lowered = HirLowerer.Lower(assembly, LibIsExternal);
        Check("calls of static functions over numbers and byte packets lower", lowered.Success, string.Join(" | ", lowered.Errors));
        Require();
        var add = lowered.Module!.Functions.Single(f => f.Name == "Lib.Counter.Add");
        var peek = lowered.Module.Functions.Single(f => f.Name == "Lib.Counter.Peek");
        Check("the library's functions that cross are declarations bound to its object: Lib::Lib.Counter.Add",
            add is { Linkage: Linkage.Import, Symbol: "Lib::Lib.Counter.Add", Blocks.Length: 0 } && peek is { Linkage: Linkage.Import, Symbol: "Lib::Lib.Counter.Peek", Blocks.Length: 0 }, $"{add.Linkage} {add.Symbol}");
        Check("the program's own function is defined", lowered.Module.Functions.Single(f => f.Name == "App.Program.Sum") is { Blocks.Length: > 0 } sum && sum.Linkage != Linkage.Import);
        var whole = HirLowerer.Lower(assembly);
        Check("in one domain the library's functions are defined", whole.Success && whole.Module!.Functions.Single(f => f.Name == "Lib.Counter.Add") is { Blocks.Length: > 0, Symbol: null or "" });
    }

    [Fact]
    public void What_does_not_cross_between_gc_domains_says_what_it_is_and_why()
    {
        var assembly = Program(
            ("Instance", (lib, C, m) => [Ret(CallOn(m.Local("c", C), lib["Twice"], I))]),
            ("Generic", (lib, C, m) => [Ret(new CallExpr(null, lib["Pick"], [I], [Int(1)], I))]),
            ("ObjectIn", (lib, C, m) => [Ret(Call(lib["Take"], I, Null(C)))]),
            ("ArrayIn", (lib, C, m) => [Ret(Call(lib["Each"], I, new NewArrayExpr(I, [Int(1)], new ArrayType(I))))]),
            ("ObjectOut", (lib, C, m) => [S(Call(lib["Make"], C)), Ret(Int(0))]),
            ("Field", (lib, C, m) => [Ret(F(m.Local("c", C), lib["Value"], I))]),
            ("Made", (lib, C, m) => [S(New(C, lib[".new"])), Ret(Int(0))]),
            ("MadeBare", (lib, C, m) => [S(New(C, null)), Ret(Int(0))]));
        var lowered = HirLowerer.Lower(assembly, LibIsExternal);
        var errors = lowered.Errors.Select(e => e.ToString()).ToList();
        Check("the program does not lower", !lowered.Success && lowered.Errors.Count == 8, string.Join(" | ", errors));
        void Says(string method, string what, string reason) => Check($"{method}: {what}: {reason}",
            errors.Contains($"App.Program.{method}: {what} belongs to the GC domain of `Lib` (a library built for another gc): {reason}. {Crosses}"), string.Join(" | ", errors.Where(e => e.StartsWith($"App.Program.{method}:", StringComparison.Ordinal))));
        Says("Instance", "`Lib.Counter.Twice`", "it is an instance method, and objects of that domain cannot be used from this one");
        Says("Generic", "`Lib.Counter.Pick`", "it is generic");
        Says("ObjectIn", "`Lib.Counter.Take`", "its parameter `c` is a `Lib.Counter`, an object of that domain that cannot cross");
        Says("ArrayIn", "`Lib.Counter.Each`", "its parameter `items` is a `i32[]`, an object of that domain that cannot cross");
        Says("ObjectOut", "`Lib.Counter.Make`", "its result is a `Lib.Counter`, an object of that domain that cannot cross");
        Says("Field", "the field `Lib.Counter.Value`", "its memory belongs to that domain and cannot be read or written from this one");
        Says("Made", "`Lib.Counter`", "its objects live in that domain's collector and cannot be made here");
        Says("MadeBare", "`Lib.Counter`", "its objects live in that domain's collector and cannot be made here");
        Check("in one domain all of it lowers", HirLowerer.Lower(assembly).Success, string.Join(" | ", HirLowerer.Lower(assembly).Errors));
    }

    /// <summary>
    /// What the lowerer says of a library that is a domain of its own: its instance methods, its struct and what makes
    /// its objects are compiled here as well. So its own methods use its own fields and make its own objects.
    /// </summary>
    [Fact(Skip = "unconfirmed: with LoweringOptions.ExternalAssemblies the bodies of the library itself are refused (its fields and objects belong to its domain); the doc comment on linkage says they are compiled here as well. Not known which is meant.")]
    public void A_library_of_another_gc_uses_its_own_fields_and_makes_its_own_objects()
    {
        var assembly = Program(ownState: true, ("Sum", (lib, C, m) => [Ret(Call(lib["Add"], I, Int(1), Int(2)))]));
        var lowered = HirLowerer.Lower(assembly, LibIsExternal);
        Check("the program lowers", lowered.Success, string.Join(" | ", lowered.Errors));
    }

    // ── Resumable bodies ───────────────────────────────────

    /// <summary>The errors of a program with class <c>R.Frame</c> (deriving from System.Iterator when asked) and one method of it.</summary>
    private static List<string> Resumable(bool derives, bool thisField, MethodFlags flags, Func<HirType, MethodBuilder, Stmt[]> body, params Parameter[] parameters)
    {
        var p = new HirProgram("R");
        var iteratorDef = new TypeDef { Namespace = "System", Name = "Iterator", Kind = TypeKind.Class, Flags = TypeFlags.Abstract };
        var iterator = p.Assembly.Add(iteratorDef);
        HirProgram.Field(iterator, iteratorDef, "current", I);
        var (frame, frameDef) = p.Type("Frame", TypeKind.Class, derives ? iterator : null);
        var Fr = HirProgram.T(frame);
        HirProgram.Field(frame, frameDef, "Value", I);
        if (thisField)
            HirProgram.Field(frame, frameDef, "$this", Fr);
        HirProgram.Method(frame, frameDef, "M", Bool, flags, MethodKind.Normal, parameters);
        var m = new MethodBuilder(frameDef.Methods[^1]);
        m.Do(body(Fr, m)).Done();
        return VmProgram.Errors(p.Assembly);
    }

    [Fact]
    public void Yield_and_await_where_they_cannot_be_say_why()
    {
        var fI = new FuncType([], I);
        void Refused(string what, List<string> errors, string error) => Check($"{what}: {error}", errors.Contains($"R.Frame.M: {error}"), string.Join(" | ", errors));
        Refused("`yield` in a method that is not an iterator", Resumable(true, true, MethodFlags.None, (_, _) => [new YieldStmt(Int(1)), Ret(True)]), "`yield` outside an iterator");
        Refused("`yield break` in a method that is not an iterator", Resumable(true, true, MethodFlags.None, (_, _) => [new YieldStmt(null), Ret(True)]), "`yield` outside an iterator");
        Refused("`await` in a method that is not async", Resumable(true, true, MethodFlags.None, (_, _) => [S(new AwaitExpr(Int(1), I)), Ret(True)]), "`await` outside an async function");
        Refused("a static iterator step", Resumable(true, true, MethodFlags.Iterator | MethodFlags.Static, (_, _) => [new YieldStmt(Int(1))]), "a resumable body belongs to an instance of its class");
        Refused("an iterator step in a class that does not derive from System.Iterator", Resumable(false, true, MethodFlags.Iterator, (_, _) => [new YieldStmt(Int(1))]),
            "an iterator step belongs to a class deriving from System.Iterator<T>");
        Refused("`this` in an iterator step whose frame keeps no `$this`", Resumable(true, false, MethodFlags.Iterator, (Fr, _) => [new YieldStmt(F(This(Fr), MemberToken.Def(1, 0), I))]),
            "`this` in an iterator of a static function");
        Refused("a lambda that uses `this` in an iterator step whose frame keeps no `$this`",
            Resumable(true, false, MethodFlags.Iterator, (Fr, m) => [Let(m.Local("f", fI), new LambdaExpr([], Ret(F(This(Fr), MemberToken.Def(1, 0), I)), fI)), new YieldStmt(Int(1))]),
            "a lambda uses `this` in a resumable body of a static function");
        Refused("a lambda that uses a parameter of an iterator step",
            Resumable(true, true, MethodFlags.Iterator, (_, m) => [Let(m.Local("f", fI), new LambdaExpr([], Ret(Arg(0)), fI)), new YieldStmt(Int(1))], HirProgram.P("n", I)),
            "a lambda in a function with `yield` or `await` uses one of its parameters (copy it into a local first)");
        Check("an iterator step as it should be lowers", Resumable(true, true, MethodFlags.Iterator, (_, _) => [new YieldStmt(Int(1))]).Count == 0, string.Join(" | ", Resumable(true, true, MethodFlags.Iterator, (_, _) => [new YieldStmt(Int(1))])));
    }

    [Fact]
    public void A_lambda_that_uses_this_in_a_structs_method_is_an_error()
    {
        var p = new HirProgram("R");
        var (point, pointDef) = p.Type("Point", TypeKind.Struct);
        var Pt = HirProgram.T(point);
        var x = HirProgram.Field(point, pointDef, "X", I);
        HirProgram.Method(point, pointDef, "M", I, MethodFlags.None);
        var m = new MethodBuilder(pointDef.Methods[^1]);
        var fI = new FuncType([], I);
        var f = m.Local("f", fI);
        m.Do(Let(f, new LambdaExpr([], Ret(F(This(Pt), x, I)), fI)), Ret(new InvokeExpr(f, [], I))).Done();
        var errors = VmProgram.Errors(p.Assembly);
        Check("the error says what to do instead", errors.SequenceEqual(["R.Point.M: a lambda cannot use `this` of a struct (copy what it needs into a local first)"]), string.Join(" | ", errors));
    }

    // ── Boxes and C strings ────────────────────────────────

    [Fact]
    public void Boxing_and_strings_to_c_without_the_core_librarys_classes_say_what_is_missing()
    {
        // interface IShape { }; static M<T>(T x, IShape s, i32 n)
        List<string> Errors(Func<HirType, HirType, Stmt[]> body)
        {
            var p = new HirProgram("B");
            var (shape, _) = p.Type("IShape", TypeKind.Interface);
            var Sh = HirProgram.T(shape);
            var T = new GenericParamType(GenericOwner.Method, 0);
            var (prog, def) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
            HirProgram.Method(prog, def, "M", I, MethodFlags.Static, MethodKind.Normal, HirProgram.P("x", T), HirProgram.P("s", Sh), HirProgram.P("n", I));
            def.Methods[^1].Generics.Add(new GenericParam("T"));
            new MethodBuilder(def.Methods[^1]).Do(body(T, Sh)).Done();
            return VmProgram.Errors(p.Assembly);
        }
        void Refused(string what, List<string> errors, string error) => Check($"{what}: {error}", errors.SequenceEqual([$"B.Program.M: {error}"]), string.Join(" | ", errors));
        Refused("boxing a number when no type gives i32 its members", Errors((T, Sh) => [S(new ConvertExpr(Arg(2), ConversionKind.Box, Sh)), Ret(Int(0))]),
            "boxing a i32 (its type's members are not in the program) is lowered in a later phase");
        Refused("unboxing to a number when no type gives i32 its members", Errors((T, Sh) => [Ret(new ConvertExpr(Arg(1, Sh), ConversionKind.Unbox, I))]),
            "unboxing a i32 is lowered in a later phase");
        Refused("a type parameter's value as an interface without the reflection classes", Errors((T, Sh) => [S(new ConvertExpr(Arg(0, T), ConversionKind.Box, Sh)), Ret(Int(0))]),
            "a type parameter's value as an any needs the reflection classes (System.Core)");
        Refused("an interface's value as a type parameter's without the reflection classes", Errors((T, Sh) => [S(new ConvertExpr(Arg(1, Sh), ConversionKind.Unbox, T)), Ret(Int(0))]),
            "an any as a type parameter's value needs the reflection classes (System.Core)");
    }
}

using Larva.Hir.Lowering;
using static Larva.Hir.Tests.E;

namespace Larva.Hir.Tests;

/// <summary>
/// HIR that lowering refuses: each case is a small program with one thing wrong, and the error it must give (the
/// method or type it is in, and a message that says what is wrong). Nothing here is lowered into a module.
/// </summary>
public sealed class LoweringErrorTests : CheckedTest
{
    /// <summary>The types the wrong bodies use, and the method <c>E.Program.M</c> they are written in.</summary>
    private sealed class World
    {
        public readonly HirProgram P = new("E");
        public readonly TypeToken Animal, Dog, Point, Empty, Shape, Color, Box, Consts, Prog;
        public readonly TypeDef DogDef, PointDef, ProgDef, BoxDef, ConstsDef, ShapeDef;
        public readonly HirType A, D, Pt, Sh, Col, Bx;
        public readonly MemberToken Legs, Age, DogNew, Bark, Size, Weight, Barked, X, Y, Area, Red, Count, Max, Table, Ratio, Helper;
        public MethodBuilder M = null!;
        public MethodDef Method = null!;

        public World()
        {
            (Animal, var animalDef) = P.Type("Animal", TypeKind.Class, flags: TypeFlags.Abstract);
            A = HirProgram.T(Animal);
            Legs = HirProgram.Field(Animal, animalDef, "Legs", I);
            (Dog, DogDef) = P.Type("Dog", TypeKind.Class, Animal);
            D = HirProgram.T(Dog);
            Age = HirProgram.Field(Dog, DogDef, "Age", I);
            DogNew = HirProgram.Method(Dog, DogDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
            new MethodBuilder(DogDef.Methods[^1]).Do().Done();
            Bark = HirProgram.Method(Dog, DogDef, "Bark", I, MethodFlags.None);
            new MethodBuilder(DogDef.Methods[^1]).Do(Ret(Int(1))).Done();
            var getSize = HirProgram.Method(Dog, DogDef, "get_Size", I, MethodFlags.None, MethodKind.Getter);
            new MethodBuilder(DogDef.Methods[^1]).Do(Ret(Int(3))).Done();
            var setWeight = HirProgram.Method(Dog, DogDef, "set_Weight", HirType.Void, MethodFlags.None, MethodKind.Setter, HirProgram.P("value", I));
            new MethodBuilder(DogDef.Methods[^1]).Do().Done();
            DogDef.Properties.Add(new PropertyDef("Size", I) { Getter = getSize.Member });
            DogDef.Properties.Add(new PropertyDef("Weight", I) { Setter = setWeight.Member });
            Size = MemberToken.Def(Dog.Index, 0);
            Weight = MemberToken.Def(Dog.Index, 1);
            DogDef.Events.Add(new EventDef("Barked", new FuncType([], HirType.Void)));
            Barked = MemberToken.Def(Dog.Index, 0);

            (Point, PointDef) = P.Type("Point", TypeKind.Struct);
            Pt = HirProgram.T(Point);
            X = HirProgram.Field(Point, PointDef, "X", I);
            Y = HirProgram.Field(Point, PointDef, "Y", I);
            (Empty, _) = P.Type("Empty", TypeKind.Struct);
            (Shape, ShapeDef) = P.Type("IShape", TypeKind.Interface);
            Sh = HirProgram.T(Shape);
            Area = HirProgram.Method(Shape, ShapeDef, "Area", I, MethodFlags.Virtual | MethodFlags.Abstract);
            (Color, var colorDef) = P.Type("Color", TypeKind.Enum);
            colorDef.Underlying = I;
            Col = HirProgram.T(Color);
            Red = HirProgram.Field(Color, colorDef, "Red", Col, FieldFlags.Static | FieldFlags.Const);
            colorDef.Fields[0] = colorDef.Fields[0] with { Value = new EnumConstant(Col, 0) };

            (Box, BoxDef) = P.Type("Box", TypeKind.Class);
            BoxDef.Generics.Add(new GenericParam("T"));
            Bx = HirProgram.T(Box);
            Count = HirProgram.Field(Box, BoxDef, "count", I, FieldFlags.Static);

            (Consts, ConstsDef) = P.Type("Consts", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
            ConstsDef.Fields.Add(new FieldDef("Max", I) { Flags = FieldFlags.Static | FieldFlags.Const, Value = HirConstant.Int(9) });
            ConstsDef.Fields.Add(new FieldDef("Table", new ArrayType(I)) { Flags = FieldFlags.Static | FieldFlags.Const, Value = new ArrayConstant(I, [HirConstant.Int(1)]) });
            ConstsDef.Fields.Add(new FieldDef("Ratio", HirType.F64) { Flags = FieldFlags.Static | FieldFlags.Const, Value = HirConstant.Int(2) });
            Max = MemberToken.Def(Consts.Index, 0);
            Table = MemberToken.Def(Consts.Index, 1);
            Ratio = MemberToken.Def(Consts.Index, 2);

            (Prog, ProgDef) = P.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
            Helper = HirProgram.Method(Prog, ProgDef, "Helper", I, MethodFlags.Static);
            new MethodBuilder(ProgDef.Methods[^1]).Do(Ret(Int(1))).Done();
        }

        /// <summary>Starts <c>static M(parameters) : result</c> of Program; the case fills its body.</summary>
        public World Begin(HirType? result = null, MethodFlags flags = MethodFlags.Static, params Parameter[] parameters)
        {
            HirProgram.Method(Prog, ProgDef, "M", result ?? I, flags, MethodKind.Normal, parameters);
            Method = ProgDef.Methods[^1];
            M = new MethodBuilder(Method);
            return this;
        }

        public HirAssembly Body(params Stmt[] statements)
        {
            if (M is null)
                Begin();
            M.Do(statements).Done();
            return P.Assembly;
        }

        /// <summary>A body that only evaluates <paramref name="e"/>.</summary>
        public HirAssembly Eval(Expr e) => Body(S(e), Ret(Int(0)));
    }

    private sealed record OddStmt : Stmt;

    private sealed record OddExpr(HirType Type) : Expr(Type);

    /// <summary>Lowering gives exactly <paramref name="error"/> (or, with <paramref name="prefix"/>, an error that starts with it) and no module.</summary>
    private void Refused(string what, HirAssembly assembly, string error, LoweringOptions? options = null, bool prefix = false)
    {
        LoweringResult lowered;
        try
        {
            lowered = HirLowerer.Lower(assembly, options ?? LoweringOptions.Default);
        }
        catch (Exception e)
        {
            Check($"{what}: {error}", false, $"lowering threw {(e is AggregateException a ? a.Flatten().InnerExceptions[0] : e).GetType().Name}: {e.Message}");
            return;
        }
        var errors = lowered.Errors.Select(e => e.ToString()).ToList();
        Check($"{what}: {error}", !lowered.Success && (prefix ? errors.Any(e => e.StartsWith(error, StringComparison.Ordinal)) : errors.Contains(error)),
            errors.Count == 0 ? "it lowered" : string.Join(" | ", errors));
    }

    private const string Later = " is lowered in a later phase";

    [Fact]
    public void Statements_that_cannot_be_lowered_say_why()
    {
        Refused("a method without a body that is not abstract", new World().Begin().P.Assembly, "E.Program.M: has no body");
        Refused("`continue` in a switch outside any loop", new World().Body(new SwitchStmt(Int(1), [new SwitchSection([new DiscardPattern()], null, new ContinueStmt())]), Ret(Int(0))),
            "E.Program.M: `continue` inside a switch that is not in a loop");
        Refused("`break` outside any loop", new World().Body(new BreakStmt(), Ret(Int(0))), "E.Program.M: `break` outside a loop or switch");
        Refused("`break` to a label no loop has", new World().Body(While(True, new BreakStmt(7)), Ret(Int(0))), "E.Program.M: no loop labelled L7");
        {
            var w = new World().Begin();
            var d = w.M.Local("d", w.D);
            Refused("`using`", w.Body(new UsingStmt(d.Local, New(w.D, w.DogNew), Blk()), Ret(Int(0))), "E.Program.M: `using`" + Later);
        }
        Refused("a statement that is not the model's", new World().Body(new OddStmt(), Ret(Int(0))), "E.Program.M: cannot lower OddStmt");
        {
            var w = new World().Begin();
            var arr = w.M.Local("arr", new ArrayType(I));
            var each = w.M.Local("each", I);
            Refused("`foreach` over an array", w.Body(Let(arr, new NewArrayExpr(I, [Int(2)], new ArrayType(I))), new ForeachStmt(each.Local, arr, Blk()), Ret(Int(0))),
                "E.Program.M: `foreach` over anything but a range" + Later);
        }
        {
            var w = new World().Begin();
            var each = w.M.Local("each", I);
            Refused("`foreach` over a range without an end", w.Body(new ForeachStmt(each.Local, new RangeExpr(Int(0), null, false, I), Blk()), Ret(Int(0))),
                "E.Program.M: `foreach` over anything but a range" + Later);
        }
    }

    [Fact]
    public void Patterns_that_cannot_be_lowered_say_why()
    {
        {
            var w = new World().Begin();
            var arr = w.M.Local("arr", new ArrayType(I));
            Refused("a list pattern", w.Eval(new IsExpr(arr, new ListPattern([new DiscardPattern()]), Bool)), "E.Program.M: list patterns" + Later);
        }
        {
            var w = new World().Begin();
            var p = w.M.Local("p", w.Pt);
            Refused("a positional pattern with fewer items than the value has fields", w.Eval(new IsExpr(p, new PositionalPattern(w.Pt, null, [new DiscardPattern()]), Bool)),
                "E.Program.M: a pattern with 1 items over 2 positions");
        }
        Refused("a positional pattern on a number", new World().Eval(new IsExpr(Int(1), new PositionalPattern(null, null, []), Bool)), "E.Program.M: positional patterns on this type" + Later);
        Refused("a property pattern on a number", new World().Eval(new IsExpr(Int(1), new PropertyPattern(null, []), Bool)), "E.Program.M: property patterns on this type" + Later);
        {
            var w = new World().Begin();
            var d = w.M.Local("d", w.D);
            Refused("a property pattern over a property without a getter",
                w.Body(Let(d, New(w.D, w.DogNew)), S(new IsExpr(d, new PropertyPattern(null, [new PropertySubpattern(w.Weight, new DiscardPattern(), MemberKind.Property)]), Bool)), Ret(Int(0))),
                "E.Program.M: Weight has no getter");
        }
        Refused("a relational pattern with an operator that does not compare", new World().Eval(new IsExpr(Int(1), new RelationalPattern(BinaryOp.And, HirConstant.Int(1)), Bool)),
            "E.Program.M: the operator And" + Later);
        {
            var w = new World().Begin();
            var d = w.M.Local("d", w.D);
            Refused("a string pattern in a program without System.String", w.Body(Let(d, New(w.D, w.DogNew)), S(new IsExpr(d, new ConstantPattern(new StringConstant("a")), Bool)), Ret(Int(0))),
                "E.Program.M: string patterns need System.String");
        }
        {
            // class System.String { new(u16[] units); } without Equals(str).
            var w = new World();
            var stringDef = new TypeDef { Namespace = "System", Name = "String", Kind = TypeKind.Class };
            var str = w.P.Assembly.Add(stringDef);
            HirProgram.Method(str, stringDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor, HirProgram.P("units", new ArrayType(HirType.Of(Primitive.U16))));
            new MethodBuilder(stringDef.Methods[^1]).Do().Done();
            w.Begin();
            var s = w.M.Local("s", HirProgram.T(str));
            Refused("a string pattern when System.String has no Equals(str)", w.Body(Let(s, Null(HirProgram.T(str))), S(new IsExpr(s, new ConstantPattern(new StringConstant("a")), Bool)), Ret(Int(0))),
                "E.Program.M: string patterns need String.Equals(str)");
        }
        {
            var w = new World().Begin();
            var d = w.M.Local("d", w.D);
            Refused("a test for a type that is not an object's", w.Body(Let(d, New(w.D, w.DogNew)), S(new IsExpr(d, new TypePattern(new ArrayType(I)), Bool)), Ret(Int(0))),
                "E.Program.M: type tests for gc [i32]" + Later);
        }
    }

    [Fact]
    public void Expressions_that_cannot_be_lowered_say_why()
    {
        World w;
        Refused("`this` in a static method", (w = new World()).Eval(F(This(w.D), w.Age, I)), "E.Program.M: `this` in a static method");
        Refused("a field by a reference (not linked)", new World().Eval(F(null, MemberToken.Ref(0), I)), "E.Program.M: fields of other assemblies" + Later);
        Refused("a method by a reference (not linked)", new World().Eval(Call(MemberToken.Ref(0), I)), "E.Program.M: methods of other assemblies" + Later);
        Refused("a property by a reference (not linked)", new World().Eval(new PropertyExpr(null, MemberToken.Ref(0), [], I)), "E.Program.M: properties of other assemblies" + Later);
        Refused("a constant that is an array", (w = new World()).Eval(F(null, w.Table, new ArrayType(I))), "E.Program.M: constants like ArrayConstant", prefix: true);
        Refused("an integer constant of a float type", (w = new World()).Eval(F(null, w.Ratio, HirType.F64)), "E.Program.M: integer constant for f64");
        Refused("an instance field without an object", (w = new World()).Eval(F(null, w.Age, I)), "E.Program.M: the instance field Age needs an object");
        Refused("a resource the program does not have", new World().Eval(new ResourceExpr("nope.bin", new ArrayType(HirType.U8))), "E.Program.M: the program has no resource \"nope.bin\"");
        Refused("an expression that is not the model's", new World().Eval(new OddExpr(I)), "E.Program.M: Odd expressions" + Later);
        Refused("a range as a value", new World().Eval(new RangeExpr(Int(1), Int(2), false, I)), "E.Program.M: Range expressions" + Later);
        Refused("a static field of a generic type from outside it, without its arguments", (w = new World()).Eval(F(null, w.Count, I)),
            "E.Program.M: a static field of the generic type E.Box is used outside it");
        Refused("an assignment to a constant", (w = new World()).Eval(Set(F(null, w.Max, I), Int(1))), "E.Program.M: assigns a constant");
        Refused("a call with type arguments the method does not take", (w = new World()).Eval(new CallExpr(null, w.Helper, [I], [], I)), "E.Program.M: calls Helper with 1 type arguments instead of 0");
        Refused("an instance method called without a receiver", (w = new World()).Eval(Call(w.Bark, I)), "E.Program.M: calls the instance method Bark without a receiver");
        Refused("a call of a number", new World().Eval(new InvokeExpr(Int(1), [], I)), "E.Program.M: calls a i32");
        Refused("a lambda that uses `this` in a static method", (w = new World()).Eval(new LambdaExpr([], Ret(F(This(w.D), w.Age, I)), new FuncType([], I))),
            "E.Program.M: a lambda cannot use `this` of a struct (copy what it needs into a local first)");
        Refused("a string literal in a program without System.String", (w = new World()).Body(Ret(new LiteralExpr(new StringConstant("a"), I))),
            "E.Program.M: string literals need System.String (with a constructor from u16[])");
        {
            w = new World().Begin();
            var d = w.M.Local("d", w.D);
            Refused("reading a property without a getter", w.Body(Let(d, New(w.D, w.DogNew)), Ret(new PropertyExpr(d, w.Weight, [], I))), "E.Program.M: the property Weight has no getter");
        }
        {
            w = new World().Begin();
            var d = w.M.Local("d", w.D);
            Refused("assigning a property without a setter", w.Body(Let(d, New(w.D, w.DogNew)), S(Set(new PropertyExpr(d, w.Size, [], I), Int(1))), Ret(Int(0))), "E.Program.M: the property Size has no setter");
        }
    }

    [Fact]
    public void Objects_that_cannot_be_made_say_why()
    {
        World w;
        Refused("new of an abstract class", (w = new World()).Eval(New(w.A, null)), "E.Program.M: E.Animal is abstract");
        Refused("new of an array type", new World().Eval(New(new ArrayType(I), null)), "E.Program.M: new of this type" + Later);
        Refused("new of an interface", (w = new World()).Eval(New(w.Sh, null)), "E.Program.M: new interface" + Later);
        Refused("new of an enum", (w = new World()).Eval(New(w.Col, null)), "E.Program.M: new enum" + Later);
        {
            w = new World().Begin();
            w.Method.Generics.Add(new GenericParam("T"));
            var T = new GenericParamType(GenericOwner.Method, 0);
            Refused("new of a type parameter without that constructor asked of it", w.Eval(New(T, null, Int(1))), "E.Program.M: no constructor requirement new(i32) on ", prefix: true);
        }
        Refused("an initializer of a property without a setter", (w = new World()).Eval(new NewExpr(w.DogNew, [], [new MemberInit(w.Size, Int(1), MemberKind.Property)], w.D)), "E.Program.M: Size has no setter");
        Refused("an initializer of an event", (w = new World()).Eval(new NewExpr(w.DogNew, [], [new MemberInit(w.Barked, Int(1), MemberKind.Event)], w.D)), "E.Program.M: event initializers" + Later);
        Refused("`with` on a number", new World().Eval(new WithExpr(Int(1), [], I)), "E.Program.M: `with` on this type" + Later);
        Refused("`with` on an enum's value", (w = new World()).Eval(new WithExpr(F(null, w.Red, w.Col), [], w.Col)), "E.Program.M: `with` on this type" + Later);
        {
            w = new World().Begin();
            var p = w.M.Local("p", w.Pt);
            Refused("`with` that sets a field of another type", w.Eval(new WithExpr(p, [new MemberInit(w.Age, Int(1))], w.Pt)), "E.Program.M: `with` sets a field of E.Dog, not of E.Point");
        }
        {
            // final class Buffer { fixed i32[] Items; new() { } }: its array is kept in the object, and no `$fixed0` gives its length.
            w = new World();
            var (buffer, bufferDef) = w.P.Type("Buffer", TypeKind.Class, flags: TypeFlags.Final);
            var items = HirProgram.Field(buffer, bufferDef, "Items", new ArrayType(I), FieldFlags.InPlace);
            var bufferNew = HirProgram.Method(buffer, bufferDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
            new MethodBuilder(bufferDef.Methods[^1]).Do().Done();
            var Bf = HirProgram.T(buffer);
            Refused("a class with an array kept in place, made without a constructor", w.Eval(New(Bf, null)), "E.Program.M: E.Buffer keeps an array in place: it is made by one of its constructors");
            w.ProgDef.Methods.RemoveAt(w.ProgDef.Methods.Count - 1);
            w.M = null!;
            Refused("a constructor that gives no length for the array kept in place", w.Eval(New(Bf, bufferNew)), "E.Program.M: E.Buffer's constructor gives no length for its array kept in place (`: fixed(n)`)");
            w.ProgDef.Methods.RemoveAt(w.ProgDef.Methods.Count - 1);
            w.M = null!;
            w.Begin(parameters: HirProgram.P("b", Bf));
            var arr = w.M.Local("arr", new ArrayType(I));
            Refused("an array kept in place read as an array", w.Body(Let(arr, F(Arg(0, Bf), items, new ArrayType(I))), Ret(Int(0))),
                "E.Program.M: an array kept in its object is reached by index and Length, not as an array");
        }
    }

    [Fact]
    public void Conversions_and_calls_through_constraints_that_do_not_hold_say_why()
    {
        World w;
        foreach (var kind in new[] { ConversionKind.Function, ConversionKind.User, ConversionKind.Box, ConversionKind.Unbox })
        {
            var lowered = HirLowerer.Lower(new World().Eval(new ConvertExpr(new LiteralExpr(new BoolConstant(true), Bool), kind, new PointerType(I))));
            Check($"a {kind} conversion of a bool to a pointer is refused", !lowered.Success && lowered.Errors.All(e => e.Where == "E.Program.M" && e.Message.Length > 10), string.Join(" | ", lowered.Errors));
        }
        {
            w = new World().Begin(parameters: HirProgram.P("x", new GenericParamType(GenericOwner.Method, 0)));
            w.Method.Generics.Add(new GenericParam("T"));
            var T = new GenericParamType(GenericOwner.Method, 0);
            Refused("a conversion of a type parameter that no requirement gives", w.Eval(new ConvertExpr(Arg(0, T), ConversionKind.User, HirType.I64)), "E.Program.M: no conversion requirement from ", prefix: true);
        }
        {
            w = new World().Begin(parameters: HirProgram.P("x", new GenericParamType(GenericOwner.Method, 0)));
            w.Method.Generics.Add(new GenericParam("T"));
            var T = new GenericParamType(GenericOwner.Method, 0);
            Refused("an interface method on a type parameter not constrained by the interface", w.Eval(CallOn(Arg(0, T), w.Area, I)), "E.Program.M: no type parameter of E.Program.M is constrained by E.IShape for Area");
        }
        Refused("an interface method on a value that is not of an interface", (w = new World()).Eval(CallOn(Int(1), w.Area, I)), "E.Program.M: calls of E.IShape.Area on values of interface types" + Later);
    }

    [Fact]
    public void Runtime_services_that_do_not_exist_or_do_not_fit_say_why()
    {
        HirAssembly Extern(string service, HirType result, MethodFlags flags, params Parameter[] parameters)
        {
            var w = new World();
            HirProgram.Method(w.Prog, w.ProgDef, "M", result, flags | MethodFlags.Extern, MethodKind.Normal, parameters);
            w.ProgDef.Methods[^1].ExternName = service;
            return w.P.Assembly;
        }
        var S = MethodFlags.Static;
        Refused("a service the runtime does not have", Extern("nope.nothing", I, S), "E.Program.M: there is no runtime service \"nope.nothing\"");
        Refused("nor does version 1 of them", Extern("larva.v1.nope.nothing", I, S), "E.Program.M: there is no runtime service \"larva.v1.nope.nothing\"");
        Refused("a service of a later version", Extern("larva.v2.time.now", HirType.I64, S), "E.Program.M: the runtime service \"larva.v2.time.now\" is of version 2; this Larva has those of version 1: update Larva");
        Refused("a version that is no number", Extern("larva.vx.time.now", HirType.I64, S), "E.Program.M: there is no runtime service \"larva.vx.time.now\"");
        Refused("a versioned service given more values than it takes", Extern("larva.v1.time.now", HirType.I64, S, HirProgram.P("x", I)), "E.Program.M: the runtime service \"larva.v1.time.now\" takes 0 values");
        Refused("a service given fewer values than it takes", Extern("time.sleep", HirType.Void, S), "E.Program.M: the runtime service \"time.sleep\" takes 1 values");
        Refused("a service given more values than it takes", Extern("time.now", HirType.I64, S, HirProgram.P("x", I)), "E.Program.M: the runtime service \"time.now\" takes 0 values");
        Refused("a service declared as an instance method", Extern("time.now", HirType.I64, MethodFlags.None), "E.Program.M: the runtime service \"time.now\" takes 0 values");
        Refused("a number where a service takes a function", Extern("thread.start", HirType.I64, S, HirProgram.P("f", I)), "E.Program.M: the runtime service \"thread.start\" takes a function, not a i32");
        Refused("the count of resources given a value", Extern("$resources.count", I, S, HirProgram.P("x", I)), "E.Program.M: \"$resources.count\" takes no value");
        Refused("a resource service that does not exist", Extern("$resources.size", I, S, HirProgram.P("x", I)), "E.Program.M: there is no resource service \"$resources.size\" taking these values");
        Refused("a resource service given no index", Extern("$resources.length", I, S), "E.Program.M: there is no resource service \"$resources.length\" taking these values");
        Refused("a resource service given a bool for the index", Extern("$resources.length", I, S, HirProgram.P("x", Bool)), "E.Program.M: there is no resource service \"$resources.length\" taking these values");
    }

    [Fact]
    public void Declarations_that_cannot_be_lowered_say_why()
    {
        World w;
        {
            w = new World();
            w.P.Assembly.Reference("Lib", "Lib", "Thing");
            Refused("an assembly that still has references", w.Body(Ret(Int(0))), "E: references to other assemblies are linked into one assembly first (HirLinker)");
        }
        {
            w = new World();
            w.P.Type("Callback", TypeKind.Func);
            Refused("a named func type", w.Body(Ret(Int(0))), "E.Callback: func types are lowered in a later phase");
        }
        {
            w = new World();
            w.P.Type("Odd", TypeKind.Class, w.Point);
            Refused("a class whose base is a struct", w.Body(Ret(Int(0))), "E.Odd: the base of a class is a class, not E.Point");
        }
        {
            w = new World();
            var (odd, oddDef) = w.P.Type("Odd", TypeKind.Class);
            oddDef.Base = new ArrayType(I);
            Refused("a class whose base is not a named type", w.Body(Ret(Int(0))), "E.Odd: the base of a class is a class, not i32[]");
        }
        {
            w = new World();
            var (loop, loopDef) = w.P.Type("Loop", TypeKind.Class);
            loopDef.Base = HirProgram.T(loop);
            Refused("a class that is its own base", w.Body(Ret(Int(0))), "E.Loop: a class cannot inherit from itself");
        }
        {
            w = new World();
            var (self, selfDef) = w.P.Type("Self", TypeKind.Struct);
            HirProgram.Field(self, selfDef, "inner", HirProgram.T(self));
            Refused("a struct that contains itself", w.Body(Ret(Int(0))), "E.Self: a struct contains itself (directly or through other structs)");
        }
        {
            w = new World();
            var (first, firstDef) = w.P.Type("First", TypeKind.Struct);
            var (second, secondDef) = w.P.Type("Second", TypeKind.Struct);
            HirProgram.Field(first, firstDef, "second", HirProgram.T(second));
            HirProgram.Field(second, secondDef, "first", HirProgram.T(first));
            var lowered = HirLowerer.Lower(w.Body(Ret(Int(0))));
            Check("two structs that contain each other", !lowered.Success && lowered.Errors.Any(e => e.Message == "a struct contains itself (directly or through other structs)" && e.Where is "E.First" or "E.Second"), string.Join(" | ", lowered.Errors));
        }
        {
            w = new World();
            var (wide, wideDef) = w.P.Type("Wide", TypeKind.Class);
            HirProgram.Field(wide, wideDef, "f", new FuncType([.. Enumerable.Repeat(I, 40)], I));
            var lowered = HirLowerer.Lower(w.Body(Ret(Int(0))));
            Check("a function value of forty parameters", !lowered.Success && lowered.Errors.Any(e => e.Message.StartsWith("a function value takes at most ", StringComparison.Ordinal) && e.Message.EndsWith(" parameters", StringComparison.Ordinal)), string.Join(" | ", lowered.Errors));
        }
        {
            w = new World();
            var (packed, packedDef) = w.P.Type("Packed", TypeKind.Class);
            HirProgram.Field(packed, packedDef, "f", new PackExpansionType(I));
            Refused("a field of a pack", w.Body(Ret(Int(0))), "E.Packed.f: the type i32... is lowered in a later phase");
        }
    }

    /// <summary>A value with <c>[ValueLayout]</c> is laid out as C would: every field has a size known here, and none holds an object.</summary>
    [Fact]
    public void A_value_with_a_layout_that_cannot_be_placed_says_which_field_and_why()
    {
        HirAssembly Laid(Func<World, HirType> fieldType, bool generic = false)
        {
            var w = new World();
            var attributeDef = new TypeDef { Namespace = "System.Runtime.InteropServices", Name = "ValueLayoutAttribute", Kind = TypeKind.Class };
            var attribute = w.P.Assembly.Add(attributeDef);
            var attributeNew = HirProgram.Method(attribute, attributeDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
            new MethodBuilder(attributeDef.Methods[^1]).Do().Done();
            var (laid, laidDef) = w.P.Type("Laid", TypeKind.Struct);
            laidDef.Attributes.Add(new HirAttribute(attributeNew, []));
            if (generic)
                laidDef.Generics.Add(new GenericParam("T"));
            HirProgram.Field(laid, laidDef, "n", I);
            HirProgram.Field(laid, laidDef, "odd", fieldType(w));
            return w.Body(Ret(Int(0)));
        }
        Refused("a field that is an object", Laid(w => w.D), "E.Laid: `odd` holds objects: a value with `[ValueLayout]` holds no objects");
        Refused("a field that is an array", Laid(_ => new ArrayType(I)), "E.Laid: `odd` holds objects: a value with `[ValueLayout]` holds no objects");
        Refused("a field of a type parameter", Laid(_ => new GenericParamType(GenericOwner.Type, 0), generic: true), "E.Laid: `odd` has no fixed size, so `[ValueLayout]` cannot place it");
        var lowered = HirLowerer.Lower(Laid(w => w.Pt));
        Check("a field that is a plain value is placed", lowered.Success, string.Join(" | ", lowered.Errors));
    }

    [Fact]
    public void Methods_declared_wrong_say_why()
    {
        World w;
        {
            w = new World();
            HirProgram.Method(w.Dog, w.DogDef, "Speak", I, MethodFlags.Virtual | MethodFlags.Override);
            new MethodBuilder(w.DogDef.Methods[^1]).Do(Ret(Int(1))).Done();
            Refused("an override of nothing", w.Body(Ret(Int(0))), "E.Dog.Speak: overrides no virtual method of a base class");
        }
        {
            w = new World();
            var animalDef = w.P.Assembly.Types[w.Animal.Index];
            HirProgram.Method(w.Animal, animalDef, "Speak", I, MethodFlags.Virtual, MethodKind.Normal, HirProgram.P("times", I));
            new MethodBuilder(animalDef.Methods[^1]).Do(Ret(Int(1))).Done();
            HirProgram.Method(w.Dog, w.DogDef, "Speak", I, MethodFlags.Virtual | MethodFlags.Override, MethodKind.Normal, HirProgram.P("times", HirType.I64));
            new MethodBuilder(w.DogDef.Methods[^1]).Do(Ret(Int(1))).Done();
            Refused("an override with other parameter types", w.Body(Ret(Int(0))), "E.Dog.Speak: overrides no virtual method of a base class");
        }
        {
            w = new World();
            var animalDef = w.P.Assembly.Types[w.Animal.Index];
            HirProgram.Method(w.Animal, animalDef, "Speak", I, MethodFlags.Virtual | MethodFlags.Final);
            new MethodBuilder(animalDef.Methods[^1]).Do(Ret(Int(1))).Done();
            HirProgram.Method(w.Dog, w.DogDef, "Speak", I, MethodFlags.Virtual | MethodFlags.Override);
            new MethodBuilder(w.DogDef.Methods[^1]).Do(Ret(Int(2))).Done();
            Refused("an override of a final method", w.Body(Ret(Int(0))), "E.Dog.Speak: overrides a final method");
        }
        {
            w = new World();
            HirProgram.Method(w.Dog, w.DogDef, "Shared", I, MethodFlags.Static | MethodFlags.Virtual);
            new MethodBuilder(w.DogDef.Methods[^1]).Do(Ret(Int(1))).Done();
            Refused("a static virtual method", w.Body(Ret(Int(0))), "E.Dog.Shared: a static method cannot be virtual");
        }
        {
            w = new World();
            w.DogDef.Interfaces.Add(w.Sh);
            Refused("a class without a method of an interface it has", w.Body(Ret(Int(0))), "E.Dog: implements E.IShape but has no method Area with its parameters");
        }
        {
            w = new World();
            w.PointDef.Interfaces.Add(w.Sh);
            HirProgram.Method(w.Point, w.PointDef, "Area", HirType.I64, MethodFlags.None);
            new MethodBuilder(w.PointDef.Methods[^1]).Do(Ret(Int(1, HirType.I64))).Done();
            Refused("a struct whose method has another result than the interface's", w.Body(Ret(Int(0))), "E.Point: implements E.IShape but has no method Area with its parameters");
        }
    }

    [Fact]
    public void A_virtual_method_with_type_parameters_is_an_error()
    {
        var w = new World();
        HirProgram.Method(w.Animal, w.P.Assembly.Types[w.Animal.Index], "Speak", I, MethodFlags.Virtual | MethodFlags.Abstract);
        w.P.Assembly.Types[w.Animal.Index].Methods[^1].Generics.Add(new GenericParam("T"));
        Refused("a virtual method with type parameters", w.Body(Ret(Int(0))), "E.Animal.Speak: a virtual method cannot be generic");
    }

    [Fact]
    public void A_lambda_that_is_not_of_a_function_type_is_an_error()
    {
        Refused("a lambda that is not of a function type", new World().Eval(new LambdaExpr([], Ret(Int(1)), I)), "E.Program.M: a lambda of type i32");
    }

    /// <summary>A lowering error names the file, line and column of the statement, in a lambda too.</summary>
    [Fact]
    public void An_error_inside_a_lambda_names_the_statement_it_is_in()
    {
        var w = new World().Begin();
        w.P.Assembly.Files.Add("E/Main.ant");
        var f = w.M.Local("f", new FuncType([], I));
        var lambda = new LambdaExpr([], Blk(new BreakStmt { At = new SourceLocation(0, 8, 13) }, Ret(Int(1))), new FuncType([], I));
        var errors = VmProgram.Errors(w.Body(new LocalStmt(f.Local, lambda) { At = new SourceLocation(0, 7, 5) }, Ret(Int(0))));
        Check("the statement inside the lambda: E/Main.ant(8,13): error: `break` outside a loop or switch (E.Program.M)",
            errors.Contains("E/Main.ant(8,13): error: `break` outside a loop or switch (E.Program.M)"), string.Join(" | ", errors));
        // A lambda whose statements say nothing of where they are: the statement that holds the lambda.
        w = new World().Begin();
        w.P.Assembly.Files.Add("E/Main.ant");
        f = w.M.Local("f", new FuncType([], I));
        lambda = new LambdaExpr([], Blk(new BreakStmt(), Ret(Int(1))), new FuncType([], I));
        errors = VmProgram.Errors(w.Body(new LocalStmt(f.Local, lambda) { At = new SourceLocation(0, 7, 5) }, Ret(Int(0))));
        Check("a lambda without positions: the statement that holds it", errors.Contains("E/Main.ant(7,5): error: `break` outside a loop or switch (E.Program.M)"), string.Join(" | ", errors));
        var error = HirLowerer.Lower(w.P.Assembly).Errors[0];
        Check("the error's parts", error is { Where: "E.Program.M", Message: "`break` outside a loop or switch", Source: not null });
        Check("an error without a position is written as where and what", new LoweringError("E.T", "wrong").ToString() == "E.T: wrong");
    }
}

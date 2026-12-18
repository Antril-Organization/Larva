using Larva.Hir.Lowering;
using static Larva.Hir.Tests.E;
using H = Larva.Hir;

namespace Larva.Hir.Tests;

/// <summary>
/// Constructs the other lowering programs do not use, written as HIR, lowered and run on the LVM: every kind of
/// statement in a body with a lambda (what the capture scan walks), guards and filters, patterns over properties and
/// positions, operands whose order matters, constants of every kind, nullable values, structs kept in objects, array
/// dimensions, and runtime services that take and give bools.
/// </summary>
public sealed class LoweringConstructTests : CheckedTest
{
    private static readonly (string Method, int? Argument, int Expected, string What)[] Cases =
    [
        ("Scan", null, 131123, "a captured variable through do-while, for, a guarded switch, a switch expression, checked, with, property and positional patterns, a region"),
        ("Filter", 7, 1, "a catch filter that holds takes the exception"),
        ("Filter", 5, 2, "a catch filter that does not hold passes it to the next clause"),
        ("Filter", 9, 3, "no filter holds: the catch-all"),
        ("Quiet", null, 1, "a try whose body cannot throw never runs its catch"),
        ("Tests", null, 111, "is T? on an object, a positional pattern without items, a property pattern through a getter"),
        ("OrderAssign", null, 155, "an assignment among the arguments: the one before it reads the old value"),
        ("OrderField", null, 177, "an assignment to a field of a local among the arguments"),
        ("OrderPattern", null, 313, "an `is` with and, or and not patterns among the arguments"),
        ("Constants", null, 297121120, "char and enum constants; static fields that start as a float, a bool, a char and an enum value"),
        ("Plus", 41, 42, "unary plus"),
        ("Access", 5, 6, "?. on a nullable value that has one"),
        ("Access", -2, -1, "?. on a nullable value that is null"),
        ("Either", 9, 9, "?? between two nullable values: the left when it has a value"),
        ("Either", 0, 4, "?? between two nullable values: the right when the left is null"),
        ("WriteBack", null, 69, "a struct's method called on a field of an object changes the object's field"),
        ("Lengths", null, 55, "the length of dimension 0 of a plain array, by a constant and by a variable"),
        ("Falls", 41, 42, "a lambda whose body ends inside a loop that always returns"),
        ("Services", null, 1, "a runtime service given a bool for an integer, and one whose integer is read as a bool"),
        ("Inherited", null, 7, "an override of a generic base's method whose parameters are an array, a nullable, a pointer and a function of its type parameter"),
    ];

    [Fact]
    public void Each_construct_lowers_and_runs_on_the_LVM()
    {
        var program = new VmProgram(Program().Assembly);
        Check("the program lowers and builds", program.Problems == "", program.Problems);
        Require();
        foreach (var (name, argument, expected, what) in Cases)
        {
            var result = argument is { } a ? program.Run($"Cx.Program.{name}", a) : program.Run($"Cx.Program.{name}");
            Check($"{name}({argument}) = {expected}: {what}", Equals(result, (long)expected), $"{result}");
        }
    }

    /// <summary>
    /// A body with a lambda is scanned for what the lambda captures before anything is lowered: what lowering then
    /// refuses in that body is refused with the same error as without the lambda.
    /// </summary>
    [Fact]
    public void A_body_with_a_lambda_and_something_not_lowered_gives_that_things_error()
    {
        (string What, Func<MethodBuilder, LocalExpr, Stmt[]> Body, string Error)[] cases =
        [
            ("`using`", (m, n) => [new UsingStmt(m.Local("r", I).Local, n, Blk(S(n)))], "`using` is lowered in a later phase"),
            ("a list pattern with a slice", (m, n) => [S(new IsExpr(n, new ListPattern([new BindingPattern(m.Local("first", I).Local, null)], 1, m.Local("rest", new ArrayType(I)).Local), Bool))], "list patterns is lowered in a later phase"),
            ("a method as a function value", (m, n) => [S(new MethodRefExpr(n, MemberToken.Def(0, 0), [], new FuncType([], I)))], "MethodRef expressions is lowered in a later phase"),
            ("an interpolated string", (m, n) => [S(new InterpolatedExpr([new InterpolationPart(n)], I))], "Interpolated expressions is lowered in a later phase"),
        ];
        foreach (bool withLambda in new[] { false, true })
        {
            foreach (var (what, body, error) in cases)
            {
                var p = new HirProgram("Cx");
                var (prog, def) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
                HirProgram.Method(prog, def, "M", I, MethodFlags.Static);
                var m = new MethodBuilder(def.Methods[^1]);
                var n = m.Local("n", I);
                var f = m.Local("f", new FuncType([], I));
                m.Do(Let(n, Int(1)));
                if (withLambda)
                    m.Do(Let(f, new LambdaExpr([], Ret(n), new FuncType([], I))));
                m.Do(body(m, n)).Do(Ret(Int(0))).Done();
                var errors = VmProgram.Errors(p.Assembly);
                Check($"{what}{(withLambda ? " in a body with a lambda" : "")}: {error}", errors.SequenceEqual([$"Cx.Program.M: {error}"]), string.Join(" | ", errors));
            }
        }
    }

    /// <summary>
    /// <c>p is Point(1, _)</c> and <c>p is Point { X: 1 }</c> where <c>p</c> is a <c>Point</c> (a struct) and the pattern names
    /// that same type: nothing to test, the members are matched as with no type named.
    /// </summary>
    [Fact(Skip = "bug: a PositionalPattern or PropertyPattern that names the struct type its value already has lowers without an error to IR that fails the type check (`a handle cast goes between gc handles to structs, not Cx.Point -> gc Larva.Object`): Narrow() tests the type of a value that is not an object")]
    public void A_pattern_that_names_the_struct_type_of_its_value_matches_its_members()
    {
        var p = new HirProgram("Cx");
        var (point, pointDef) = p.Type("Point", TypeKind.Struct);
        var Pt = HirProgram.T(point);
        var x = HirProgram.Field(point, pointDef, "X", I);
        HirProgram.Field(point, pointDef, "Y", I);
        var (prog, progDef) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        HirProgram.Method(prog, progDef, "M", I, MethodFlags.Static);
        var m = new MethodBuilder(progDef.Methods[^1]);
        var a = m.Local("p", Pt);
        var r = m.Local("r", I);
        m.Do(Let(r, Int(0)), Let(a, new DefaultExpr(Pt)), S(Set(F(a, x, I), Int(1))),
            If(new IsExpr(a, new PositionalPattern(Pt, null, [new ConstantPattern(HirConstant.Int(1)), new DiscardPattern()]), Bool), S(AddTo(r, Int(1)))),
            If(new IsExpr(a, new PropertyPattern(Pt, [new PropertySubpattern(x, new ConstantPattern(HirConstant.Int(1)))]), Bool), S(AddTo(r, Int(10)))),
            Ret(r)).Done();
        var program = new VmProgram(p.Assembly);
        Check("the program lowers and builds", program.Problems == "", program.Problems);
        Require();
        Check("both patterns match", Equals(program.Run("Cx.Program.M"), 11L), $"{program.Run("Cx.Program.M")}");
    }

    private static HirProgram Program()
    {
        var p = new HirProgram("Cx");
        var F64 = HirType.F64;
        var NI = new NullableType(I);
        static InvokeExpr Invoke(Expr function, HirType result, params Expr[] args) => new(function, args, result);
        static LiteralExpr Const(int v) => Int(v);

        // class Error { i32 Code; new(i32 code) { Code = code; } }
        var (error, errorDef) = p.Type("Error", TypeKind.Class);
        var Er = HirProgram.T(error);
        var code = HirProgram.Field(error, errorDef, "Code", I);
        var errorNew = HirProgram.Method(error, errorDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor, HirProgram.P("code", I));
        new MethodBuilder(errorDef.Methods[^1]).Do(S(Set(F(This(Er), code, I), Arg(0)))).Done();

        // struct Point { i32 X, Y; Scale(k) { X *= k; Y *= k; } }   struct Empty { }
        var (point, pointDef) = p.Type("Point", TypeKind.Struct);
        var Pt = HirProgram.T(point);
        var x = HirProgram.Field(point, pointDef, "X", I);
        var y = HirProgram.Field(point, pointDef, "Y", I);
        var scale = HirProgram.Method(point, pointDef, "Scale", HirType.Void, MethodFlags.None, MethodKind.Normal, HirProgram.P("k", I));
        new MethodBuilder(pointDef.Methods[^1]).Do(S(MulTo(F(This(Pt), x, I), Arg(0))), S(MulTo(F(This(Pt), y, I), Arg(0)))).Done();
        var (empty, _) = p.Type("Empty", TypeKind.Struct);
        var Em = HirProgram.T(empty);

        // abstract class Animal { }   class Dog : Animal { new() { } Size { get => 3; } }
        var (animal, _) = p.Type("Animal", TypeKind.Class, flags: TypeFlags.Abstract);
        var A = HirProgram.T(animal);
        var (dog, dogDef) = p.Type("Dog", TypeKind.Class, animal);
        var D = HirProgram.T(dog);
        var dogNew = HirProgram.Method(dog, dogDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
        new MethodBuilder(dogDef.Methods[^1]).Do().Done();
        var getSize = HirProgram.Method(dog, dogDef, "get_Size", I, MethodFlags.None, MethodKind.Getter);
        new MethodBuilder(dogDef.Methods[^1]).Do(Ret(Int(3))).Done();
        dogDef.Properties.Add(new PropertyDef("Size", I) { Getter = getSize.Member });
        var size = MemberToken.Def(dog.Index, 0);

        // class Holder { Point P; new() { } }
        var (holder, holderDef) = p.Type("Holder", TypeKind.Class);
        var Ho = HirProgram.T(holder);
        var held = HirProgram.Field(holder, holderDef, "P", Pt);
        var holderNew = HirProgram.Method(holder, holderDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
        new MethodBuilder(holderDef.Methods[^1]).Do().Done();

        // enum Color : i32 { Red, Green, Blue }
        var (color, colorDef) = p.Type("Color", TypeKind.Enum);
        colorDef.Underlying = I;
        var Col = HirProgram.T(color);

        // static class Consts { const char Letter = 'x'; const Color Tint = Green; static f64 Half = 0.5; static bool Flag = true; static char Mark = 'a'; static Color Shade = Blue; }
        var (consts, constsDef) = p.Type("Consts", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        MemberToken Constant(string name, HirType type, HirConstant value, bool isConst)
        {
            constsDef.Fields.Add(new FieldDef(name, type) { Flags = FieldFlags.Static | (isConst ? FieldFlags.Const : FieldFlags.None), Value = value, Access = Access.Public });
            return MemberToken.Def(consts.Index, constsDef.Fields.Count - 1);
        }
        var letter = Constant("Letter", HirType.Char, new CharConstant('x'), true);
        var tint = Constant("Tint", Col, new EnumConstant(Col, 1), true);
        var half = Constant("Half", F64, FloatConstant.Of(0.5), false);
        var flag = Constant("Flag", Bool, new BoolConstant(true), false);
        var mark = Constant("Mark", HirType.Char, new CharConstant('a'), false);
        var shade = Constant("Shade", Col, new EnumConstant(Col, 2), false);

        // static class System.Fail { static Overflow() { throw new Error(99); } }: what `checked` calls when a value does not fit.
        var failDef = new TypeDef { Namespace = "System", Name = "Fail", Kind = TypeKind.Class, Flags = TypeFlags.Static | TypeFlags.Abstract };
        var fail = p.Assembly.Add(failDef);
        HirProgram.Method(fail, failDef, "Overflow", HirType.Void, MethodFlags.Static);
        new MethodBuilder(failDef.Methods[^1]).Do(Throw(New(Er, errorNew, Int(99)))).Done();

        var (prog, progDef) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        MethodBuilder M(string name, params Parameter[] parameters)
        {
            HirProgram.Method(prog, progDef, name, I, MethodFlags.Static, MethodKind.Normal, parameters);
            return new MethodBuilder(progDef.Methods[^1]);
        }
        MemberToken Last() => MemberToken.Def(prog.Index, progDef.Methods.Count - 1);
        var n = HirProgram.P("n", I);

        // Add3(a, b, c) => a * 100 + b * 10 + c
        M("Add3", HirProgram.P("a", I), HirProgram.P("b", I), HirProgram.P("c", I)).Do(Ret(Add(Add(Mul(Arg(0), Int(100)), Mul(Arg(1), Int(10))), Arg(2)))).Done();
        var add3 = Last();

        // Scan(): see the case.
        {
            var m = M("Scan");
            var fIV = new FuncType([I], HirType.Void);
            var total = m.Local("total", I);
            var add = m.Local("add", fIV);
            var v = m.Local("v", I);
            var k = m.Local("k", I);
            var j = m.Local("j", I);
            var picked = m.Local("x", I);
            var a = m.Local("p", Pt);
            var b = m.Local("q", Pt);
            Stmt Adds(int amount) => S(Invoke(add, HirType.Void, Const(amount)));
            m.Do(
                Let(total, Int(0)),
                Let(add, new LambdaExpr([v.Local], Blk(S(AddTo(total, v))), fIV)),
                Let(k, Int(0)),
                new DoWhileStmt(Blk(Adds(1), S(Inc(k))), Lt(k, Int(3))),
                new ForStmt([Let(j, Int(0))], Lt(j, Int(2)), [Inc(j)], Adds(10)),
                new SwitchStmt(total, [
                    new SwitchSection([new OrPattern(new AndPattern(new RelationalPattern(BinaryOp.GreaterEqual, HirConstant.Int(20)), new NotPattern(new ConstantPattern(HirConstant.Int(99)))), new ConstantPattern(HirConstant.Int(5)))],
                        Eq(k, Int(4)), Adds(5000)),
                    new SwitchSection([new ConstantPattern(HirConstant.Int(23))], Eq(k, Int(3)), Adds(100)),
                    new SwitchSection([new DiscardPattern()], null, Adds(7000)),
                ]),
                Let(picked, new SwitchExpr(total, [
                    new SwitchArm(new ConstantPattern(HirConstant.Int(123)), Eq(k, Int(3)), Int(1)),
                    new SwitchArm(new DiscardPattern(), null, Int(2)),
                ], I)),
                S(Invoke(add, HirType.Void, new CheckedExpr(Mul(picked, Int(1000)), true, I))),
                Let(a, new DefaultExpr(Pt)),
                S(Set(F(a, x, I), Int(1))),
                Let(b, new WithExpr(a, [new MemberInit(y, Int(5))], Pt)),
                If(new IsExpr(b, new PropertyPattern(null, [new PropertySubpattern(x, new ConstantPattern(HirConstant.Int(1))), new PropertySubpattern(y, new ConstantPattern(HirConstant.Int(5)))]), Bool), Adds(10000)),
                If(new IsExpr(b, new PositionalPattern(null, null, [new ConstantPattern(HirConstant.Int(1)), new DiscardPattern()]), Bool), Adds(20000)),
                new RegionStmt(Blk(Adds(100000))),
                Ret(total)).Done();
        }
        // Filter(n): r = 0; try { throw new Error(n); } catch (Error e) when (e.Code == 7) { r = 1; } catch (Error e2) when (e2.Code == 5) { r = 2; } catch { r = 3; } return r;
        {
            var m = M("Filter", n);
            var r = m.Local("r", I);
            var e = m.Local("e", Er);
            var e2 = m.Local("e2", Er);
            m.Do(Let(r, Int(0)),
                Try(Blk(Throw(New(Er, errorNew, Arg(0)))), [
                    new H.CatchClause(Er, e.Local, Eq(F(e, code, I), Int(7)), Blk(S(Set(r, Int(1))))),
                    new H.CatchClause(Er, e2.Local, Eq(F(e2, code, I), Int(5)), Blk(S(Set(r, Int(2))))),
                    new H.CatchClause(null, -1, null, Blk(S(Set(r, Int(3))))),
                ]),
                Ret(r)).Done();
        }
        // Quiet(): r = 0; try { r = 1; } catch { r = 2; } return r;
        {
            var m = M("Quiet");
            var r = m.Local("r", I);
            m.Do(Let(r, Int(0)), Try(Blk(S(Set(r, Int(1)))), [new H.CatchClause(null, -1, null, Blk(S(Set(r, Int(2)))))]), Ret(r)).Done();
        }
        // Tests(): Animal a = new Dog(); if (a is Dog?) r += 1; Empty e = default; if (e is Empty()) r += 10; d = new Dog(); if (d is Dog { Size: 3 }) r += 100; if (d is Dog { Size: 4 }) r += 1000;
        {
            var m = M("Tests");
            var a = m.Local("a", A);
            var e = m.Local("e", Em);
            var d = m.Local("d", D);
            var r = m.Local("r", I);
            Pattern Sized(int wanted) => new PropertyPattern(D, [new PropertySubpattern(size, new ConstantPattern(HirConstant.Int(wanted)), MemberKind.Property)]);
            m.Do(Let(r, Int(0)),
                Let(a, new ConvertExpr(New(D, dogNew), ConversionKind.Upcast, A)),
                If(Is(a, new NullableType(D)), S(AddTo(r, Int(1)))),
                Let(e, new DefaultExpr(Em)),
                If(new IsExpr(e, new PositionalPattern(null, null, []), Bool), S(AddTo(r, Int(10)))),
                Let(d, New(D, dogNew)),
                If(new IsExpr(d, Sized(3), Bool), S(AddTo(r, Int(100)))),
                If(new IsExpr(d, Sized(4), Bool), S(AddTo(r, Int(1000)))),
                Ret(r)).Done();
        }
        // OrderAssign(): i = 1; return Add3(i, i = 5, i);
        {
            var m = M("OrderAssign");
            var i = m.Local("i", I);
            m.Do(Let(i, Int(1)), Ret(Call(add3, I, i, Set(i, Int(5)), i))).Done();
        }
        // OrderField(): p = default; p.X = 1; return Add3(p.X, p.X = 7, p.X);
        {
            var m = M("OrderField");
            var a = m.Local("p", Pt);
            m.Do(Let(a, new DefaultExpr(Pt)), S(Set(F(a, x, I), Int(1))), Ret(Call(add3, I, F(a, x, I), Set(F(a, x, I), Int(7)), F(a, x, I)))).Done();
        }
        // OrderPattern(): i = 3; return Add3(i, i is ((> 0 and < 5) or not 3) ? 1 : 0, i);
        {
            var m = M("OrderPattern");
            var i = m.Local("i", I);
            var pattern = new OrPattern(new AndPattern(new RelationalPattern(BinaryOp.Greater, HirConstant.Int(0)), new RelationalPattern(BinaryOp.Less, HirConstant.Int(5))), new NotPattern(new ConstantPattern(HirConstant.Int(3))));
            m.Do(Let(i, Int(3)), Ret(Call(add3, I, i, new ConditionalExpr(new IsExpr(i, pattern, Bool), Int(1), Int(0), I), i))).Done();
        }
        // Constants(): (i32)Letter + (i32)Tint * 1000 + (i32)(Half * 4.0) * 10000 + (Flag ? 100000 : 0) + (i32)Mark * 1000000 + (i32)Shade * 100000000
        {
            var m = M("Constants");
            Expr Number(Expr value, ConversionKind kind = ConversionKind.Numeric) => new ConvertExpr(value, kind, I);
            m.Do(Ret(Add(Add(Add(Add(Add(
                Number(F(null, letter, HirType.Char)),
                Mul(Number(F(null, tint, Col), ConversionKind.Enum), Int(1000))),
                Mul(Number(new BinaryExpr(BinaryOp.Multiply, F(null, half, F64), new LiteralExpr(FloatConstant.Of(4.0), F64), F64)), Int(10000))),
                new ConditionalExpr(F(null, flag, Bool), Int(100000), Int(0), I)),
                Mul(Number(F(null, mark, HirType.Char)), Int(1000000))),
                Mul(Number(F(null, shade, Col), ConversionKind.Enum), Int(100000000))))).Done();
        }
        // Plus(n) => +n + 1
        M("Plus", n).Do(Ret(Add(new UnaryExpr(UnaryOp.Plus, Arg(0), I), Int(1)))).Done();
        // Access(n): i32? m = null; if (n >= 0) m = n; return (m?.(it + 1)) ?? -1;
        {
            var m = M("Access", n);
            var maybe = m.Local("m", NI);
            m.Do(Let(maybe, new DefaultExpr(NI)),
                If(Not(Lt(Arg(0), Int(0))), S(Set(maybe, new ConvertExpr(Arg(0), ConversionKind.Wrap, NI)))),
                Ret(new CoalesceExpr(new ConditionalAccessExpr(maybe, new ConvertExpr(Add(new ReceiverExpr(I), Int(1)), ConversionKind.Wrap, NI), NI), Int(-1), I))).Done();
        }
        // Either(n): i32? a = null; if (0 < n) a = n; i32? b = 4; i32? c = a ?? b; return c ?? 0;
        {
            var m = M("Either", n);
            var a = m.Local("a", NI);
            var b = m.Local("b", NI);
            var c = m.Local("c", NI);
            m.Do(Let(a, new DefaultExpr(NI)),
                If(Lt(Int(0), Arg(0)), S(Set(a, new ConvertExpr(Arg(0), ConversionKind.Wrap, NI)))),
                Let(b, new ConvertExpr(Int(4), ConversionKind.Wrap, NI)),
                Let(c, new CoalesceExpr(a, b, NI)),
                Ret(new CoalesceExpr(c, Int(0), I))).Done();
        }
        // WriteBack(): h = new Holder(); h.P.X = 2; h.P.Y = 3; h.P.Scale(3); return h.P.X * 10 + h.P.Y;
        {
            var m = M("WriteBack");
            var h = m.Local("h", Ho);
            Expr P() => F(h, held, Pt);
            m.Do(Let(h, New(Ho, holderNew)), S(Set(F(P(), x, I), Int(2))), S(Set(F(P(), y, I), Int(3))),
                S(CallOn(P(), scale, HirType.Void, Int(3))),
                Ret(Add(Mul(F(P(), x, I), Int(10)), F(P(), y, I)))).Done();
        }
        // Lengths(): arr = new i32[5]; d = 0; return arr.GetLength(0) * 10 + arr.GetLength(d);
        {
            var m = M("Lengths");
            var ints = new ArrayType(I);
            var arr = m.Local("arr", ints);
            var d = m.Local("d", I);
            m.Do(Let(arr, new NewArrayExpr(I, [Int(5)], ints)), Let(d, Int(0)),
                Ret(Add(Mul(new ArrayLengthExpr(arr, I) { Dimension = Int(0) }, Int(10)), new ArrayLengthExpr(arr, I) { Dimension = d }))).Done();
        }
        // Falls(n): f = x => { while (true) { return x + 1; } }; return f(n);
        {
            var m = M("Falls", n);
            var fII = new FuncType([I], I);
            var f = m.Local("f", fII);
            var lx = m.Local("x", I);
            m.Do(Let(f, new LambdaExpr([lx.Local], Blk(While(True, Ret(Add(lx, Int(1))))), fII)), Ret(Invoke(f, I, Arg(0)))).Done();
        }
        // static extern Nap(bool ms) = "larva.v1.time.sleep";  static extern Alive() : bool = "thread.id" (a name from before they said their version);  Services(): Nap(true); return Alive() ? 1 : 0;
        {
            var nap = HirProgram.Method(prog, progDef, "Nap", HirType.Void, MethodFlags.Static | MethodFlags.Extern, MethodKind.Normal, HirProgram.P("ms", Bool));
            progDef.Methods[^1].ExternName = "larva.v1.time.sleep";
            var alive = HirProgram.Method(prog, progDef, "Alive", Bool, MethodFlags.Static | MethodFlags.Extern);
            progDef.Methods[^1].ExternName = "thread.id";
            M("Services").Do(S(Call(nap, HirType.Void, True)), Ret(new ConditionalExpr(Call(alive, Bool), Int(1), Int(0), I))).Done();
        }
        // abstract class Base<T> { abstract Pick(T[] items, T? maybe, T* at, func<> : T make) : i32; }
        // class Derived : Base<i32> { new() { } override Pick(i32[] items, i32? maybe, i32* at, func<> : i32 make) => make() + (i32)items.Length + (maybe ?? 0); }
        // Inherited(): Base<i32> b = new Derived(); return b.Pick(new i32[2], 1, null, () => 4);
        {
            var T = new GenericParamType(GenericOwner.Type, 0);
            Parameter[] Parameters(HirType t) => [HirProgram.P("items", new ArrayType(t)), HirProgram.P("maybe", new NullableType(t)), HirProgram.P("at", new PointerType(t)), HirProgram.P("make", new FuncType([], t))];
            var (generic, genericDef) = p.Type("Base", TypeKind.Class, flags: TypeFlags.Abstract);
            genericDef.Generics.Add(new GenericParam("T"));
            var pick = HirProgram.Method(generic, genericDef, "Pick", I, MethodFlags.Virtual | MethodFlags.Abstract, MethodKind.Normal, Parameters(T));
            var baseOfInt = HirType.Named(generic, I);
            var (derived, derivedDef) = p.Type("Derived", TypeKind.Class);
            derivedDef.Base = baseOfInt;
            var De = HirProgram.T(derived);
            var derivedNew = HirProgram.Method(derived, derivedDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
            new MethodBuilder(derivedDef.Methods[^1]).Do().Done();
            HirProgram.Method(derived, derivedDef, "Pick", I, MethodFlags.Virtual | MethodFlags.Override, MethodKind.Normal, Parameters(I));
            new MethodBuilder(derivedDef.Methods[^1]).Do(Ret(Add(Add(
                Invoke(Arg(3, new FuncType([], I)), I),
                new ArrayLengthExpr(Arg(0, new ArrayType(I)), I)),
                new CoalesceExpr(Arg(1, NI), Int(0), I)))).Done();
            var m = M("Inherited");
            var b = m.Local("b", baseOfInt);
            m.Do(Let(b, new ConvertExpr(New(De, derivedNew), ConversionKind.Upcast, baseOfInt)),
                Ret(new CallExpr(b, pick, [I], [new NewArrayExpr(I, [Int(2)], new ArrayType(I)), new ConvertExpr(Int(1), ConversionKind.Wrap, NI), new DefaultExpr(new PointerType(I)), new LambdaExpr([], Ret(Int(4)), new FuncType([], I))], I))).Done();
        }
        return p;
    }
}

using System.Numerics;
using Larva.IR;
using Larva.IR.Lowering;
using Larva.IR.Text;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// What monomorphization makes of generic code beyond substituting types: requirements met by constants worked out per
/// type, the instances of a generic function gathered into an array, and what cannot be instantiated refused.
/// </summary>
public sealed class MonomorphizerTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, Bool = IrType.Bool;

    // ── Constants per type ─────────────────────────────────────────

    /// <summary>
    /// <code>
    /// fn calc&lt;T: Big() -> T + One() -> T + op+ + op* + op- + op/ + op% + op&lt;&gt;(x: T) -> T {
    ///     let a = T.Big + T.Big; let b = a * T.Big; let c = b - T.One; let d = c / T.Big; let e = c % T.Big;
    ///     if d &lt; e { c } else { e }
    /// }
    /// </code>
    /// with <c>Big</c> and <c>One</c> given per type by functions that return a constant.
    /// </summary>
    private static IrFunction Calc()
    {
        var t = IrType.Param(0);
        var f = new FunctionBuilder("calc", t);
        f.Generic("T", TypeConstraint.Copy);
        int big = f.Require(0, new Requirement("Big", [], t)), one = f.Require(0, new Requirement("One", [], t));
        int plus = f.Require(0, new Requirement("op+", [t, t], t)), times = f.Require(0, new Requirement("op*", [t, t], t)), minus = f.Require(0, new Requirement("op-", [t, t], t));
        int over = f.Require(0, new Requirement("op/", [t, t], t)), rem = f.Require(0, new Requirement("op%", [t, t], t)), less = f.Require(0, new Requirement("op<", [t, t], Bool));
        f.Argument(t, "x");
        int bigValue = f.Local(t, "big"), oneValue = f.Local(t, "one");
        int a = f.Local(t, "a"), b = f.Local(t, "b"), c = f.Local(t, "c"), d = f.Local(t, "d"), e = f.Local(t, "e"), lt = f.Local(Bool, "lt");
        int[] next = [.. Enumerable.Range(0, 8).Select(_ => f.NewBlock())];
        int then = f.NewBlock(), otherwise = f.NewBlock();
        f.CallRequired(0, big, [], bigValue, next[0]);
        f.At(next[0]).CallRequired(0, one, [], oneValue, next[1]);
        f.At(next[1]).CallRequired(0, plus, [Copy(bigValue), Copy(bigValue)], a, next[2]);
        f.At(next[2]).CallRequired(0, times, [Copy(a), Copy(bigValue)], b, next[3]);
        f.At(next[3]).CallRequired(0, minus, [Copy(b), Copy(oneValue)], c, next[4]);
        f.At(next[4]).CallRequired(0, over, [Copy(c), Copy(bigValue)], d, next[5]);
        f.At(next[5]).CallRequired(0, rem, [Copy(c), Copy(bigValue)], e, next[6]);
        f.At(next[6]).CallRequired(0, less, [Copy(d), Copy(e)], lt, next[7]);
        f.At(next[7]).If(Copy(lt), then, otherwise);
        f.At(then).Assign(FunctionBuilder.ReturnPlace, Copy(c)).Return();
        f.At(otherwise).Assign(FunctionBuilder.ReturnPlace, Copy(e)).Return();
        return f.Build();
    }

    private static IrFunction Constant(string name, Operand value)
    {
        var f = new FunctionBuilder(name, ((ConstOperand)value).Type);
        f.Assign(FunctionBuilder.ReturnPlace, value).Return();
        return f.Build();
    }

    private static IrFunction Caller(string name, IrType type, Operand argument)
    {
        var f = new FunctionBuilder(name, type);
        int done = f.NewBlock();
        f.Call(0, [type], [argument], FunctionBuilder.ReturnPlace, done);
        f.At(done).Return();
        return f.Build();
    }

    private static readonly (string Name, IrType Type, Operand Big, Operand One)[] Numbers =
    [
        ("i32", IrType.I32, Int(7), Int(1)),
        ("u8", IrType.U8, Int(200, IrType.U8), Int(1, IrType.U8)),
        ("i8", IrType.I8, Int(100, IrType.I8), Int(1, IrType.I8)),
        ("i128", IrType.I128, Int(BigInteger.Pow(2, 60), IrType.I128), Int(1, IrType.I128)),
        ("f64", IrType.F64, Float(1.5), Float(1.0)),
        ("f32", IrType.F32, Float32(1.5f), Float32(1.0f)),
    ];

    private static IrModule CalcModule()
    {
        var functions = new List<IrFunction> { Calc() };
        var implementations = new List<Implementation>();
        foreach (var (name, type, big, one) in Numbers)
        {
            implementations.Add(new Implementation("Big", functions.Count));
            functions.Add(Constant($"{name}_big", big));
            implementations.Add(new Implementation("One", functions.Count));
            functions.Add(Constant($"{name}_one", one));
            functions.Add(Caller($"calc_{name}", type, one));
        }
        return new IrModule([], [.. functions]) { Implementations = [.. implementations] };
    }

    [Fact]
    public void Requirements_met_by_constants_are_worked_out_for_each_type()
    {
        var result = Compiler.Compile(CalcModule(), new CompilationOptions { Entry = "" });
        Assert.True(result.Success, string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
        var vm = new Interpreter(result.Il!);
        // i32: a = 14, b = 98, c = 97, d = 13, e = 6; 13 < 6 is false: e.
        Assert.Equal(6L, vm.Run("calc_i32"));
        // u8 wraps: a = 400 → 144, b = 28800 → 128, c = 127, d = 0, e = 127; 0 < 127: c.
        Assert.Equal(127UL, vm.Run("calc_u8"));
        // i8 wraps around its sign: a = 200 → -56, b = -5600 → 32, c = 31, d = 0, e = 31; 0 < 31: c.
        Assert.Equal(31L, vm.Run("calc_i8"));
        // i128: a = 2^61, b = 2^121, c = 2^121 - 1, d = 2^61 - 1, e = 2^60 - 1; d < e is false: e.
        Assert.Equal(BigInteger.Pow(2, 60) - 1, vm.Run("calc_i128"));
        // f64: a = 3, b = 4.5, c = 3.5, d = 2.33…, e = 3.5 % 1.5 = 0.5; d < e is false: e.
        Assert.Equal(0.5, vm.Run("calc_f64"));
        Assert.Equal(0.5, Convert.ToDouble(vm.Run("calc_f32")));

        // The instances are the constants themselves: nothing is computed, called or branched on at run time.
        var concrete = result.Concrete!;
        string Body(string name) => string.Join(" ", concrete.Functions.Single(f => f.Name == name).Blocks.SelectMany(b => b.Statements.Select(s => IrPrinter.Format(s, concrete)).Append(IrPrinter.Format(b.Terminator, concrete))));
        Assert.Equal("_0 = const 6_i32; return;", Body("calc<i32>"));
        Assert.Equal("_0 = const 127_u8; return;", Body("calc<u8>"));
        Assert.Equal("_0 = const 31_i8; return;", Body("calc<i8>"));
        Assert.Equal($"_0 = const {BigInteger.Pow(2, 60) - 1}_i128; return;", Body("calc<i128>"));
        // Floats: + - * / are worked out, % is left to run (as are the comparison and the branch that depend on it).
        Assert.Equal("_8 = Rem(const 3.5_f64, const 1.5_f64); _9 = Lt(const 2.3333333333333335_f64, copy _8); if copy _9 -> [true: bb1, false: bb2]; _0 = const 3.5_f64; return; _0 = copy _8; return;", Body("calc<f64>"));
        Assert.DoesNotContain(concrete.Functions, f => f.Name.StartsWith("calc<") && f.Blocks.Any(b => b.Terminator is CallTerminator));
    }

    [Fact]
    public void A_requirement_nothing_meets_is_refused_when_instantiated()
    {
        // calc::<bool>: no `Big() -> bool`.
        var module = CalcModule();
        module = module with { Functions = [.. module.Functions, Caller("calc_bool", Bool, Bool(true))] };
        var error = Assert.Throws<InvalidOperationException>(() => Monomorphizer.Run(module, GenericsMode.Specialize));
        Assert.Equal("calc: `Big() -> bool` is not provided", error.Message);

        // Two functions meet `One() -> i32`.
        var twice = CalcModule();
        twice = twice with { Functions = [.. twice.Functions, Constant("other_one", Int(1))], Implementations = [.. twice.Implementations, new Implementation("One", twice.Functions.Length)] };
        error = Assert.Throws<InvalidOperationException>(() => Monomorphizer.Run(twice, GenericsMode.Specialize));
        Assert.Equal("calc: `One() -> i32` is ambiguous: i32_one, other_one", error.Message);

        // `impl` of a requirement nothing provides.
        var f = new FunctionBuilder("f", Unit);
        int code = f.Local(new FunctionType([I32], I32), "code");
        f.Assign(code, Rvalue.Implementation(new Requirement("Missing", [I32], I32))).Return();
        error = Assert.Throws<InvalidOperationException>(() => Monomorphizer.Run(new IrModule([], [f.Build()]), GenericsMode.Specialize));
        Assert.Equal("`impl Missing(i32) -> i32` is not provided", error.Message);
    }

    // ── Instances ──────────────────────────────────────────────────

    /// <summary>
    /// <code>
    /// fn size&lt;T&gt;() -> i64 { SizeOf(T) as i64 }
    /// fn sizes() -> i64 { size::&lt;i32&gt;(); size::&lt;i64&gt;(); size::&lt;u8&gt;(); size::&lt;i32&gt;();
    ///                    let all = instances size; let total = len(all) * 100; for f in all { total += f() } total }
    /// </code>
    /// </summary>
    private static IrModule SizesModule(bool use = true)
    {
        var size = new FunctionBuilder("size", IrType.I64);
        size.Generic("T", TypeConstraint.FixedSize);
        int bytes = size.Local(IrType.U64, "bytes");
        size.Assign(bytes, Rvalue.SizeOf(IrType.Param(0))).Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(bytes), IrType.I64)).Return();

        var code = new FunctionType([], IrType.I64);
        var f = new FunctionBuilder("sizes", IrType.I64);
        int all = f.Local(IrType.Box(IrType.ArrayOf(code)), "all");
        int total = f.Local(IrType.I64, "total", mutable: true), each = f.Local(IrType.I64, "each", mutable: true);
        int length = f.Local(IrType.U64, "length"), i = f.Local(IrType.U64, "i", mutable: true);
        int more = f.Local(Bool, "more", mutable: true);
        int callee = f.Local(code, "callee", mutable: true);
        int head = f.NewBlock(), body = f.NewBlock(), after = f.NewBlock(), exit = f.NewBlock();
        if (use)
        {
            foreach (var type in new[] { IrType.I32, IrType.I64, IrType.U8, IrType.I32 })
            {
                int next = f.NewBlock();
                f.Call(0, [type], [], each, next);
                f.At(next);
            }
        }
        f.Assign(all, Rvalue.Instances(0))
         .Assign(length, Rvalue.Len(new Place(all).Deref()))
         .Assign(total, Rvalue.Cast(Copy(length), IrType.I64))
         .Assign(total, Rvalue.Binary(BinaryOp.Mul, Copy(total), Int(100, IrType.I64)))
         .Assign(i, Int(0, IrType.U64)).Goto(head);
        f.At(head).Assign(more, Rvalue.Binary(BinaryOp.Lt, Copy(i), Copy(length))).If(Copy(more), body, exit);
        f.At(body).Assign(callee, Copy(new Place(all).Deref().Index(i))).CallIndirect(Copy(callee), [], each, after);
        f.At(after).Assign(total, Rvalue.Binary(BinaryOp.Add, Copy(total), Copy(each)))
         .Assign(i, Rvalue.Binary(BinaryOp.Add, Copy(i), Int(1, IrType.U64))).Goto(head);
        f.At(exit).Assign(FunctionBuilder.ReturnPlace, Copy(total)).Return();
        return new IrModule([], [size.Build(), f.Build()]);
    }

    [Fact]
    public void Instances_is_an_array_of_the_specialized_copies_of_a_generic_function()
    {
        var options = new CompilationOptions { Entry = "sizes", Generics = GenericsMode.Specialize };
        var result = Compiler.Compile(SizesModule(), options);
        Assert.True(result.Success, string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
        // Three instances (i32 asked twice is one): 300 + 4 + 8 + 1.
        Assert.Equal(313L, new Interpreter(result.Il!).Run("sizes"));

        var concrete = result.Concrete!;
        Assert.Equal(["sizes", "size<i32>", "size<i64>", "size<u8>"], concrete.Functions.Select(f => f.Name));
        var sizes = concrete.Functions[0];
        Assert.Equal(new LocalDecl(IrType.U64, "$instance", Mutable: true), sizes.Locals[^1]);
        int index = sizes.Locals.Length - 1;
        var filled = sizes.Blocks.SelectMany(b => b.Statements).Select(s => IrPrinter.Format(s, concrete)).Where(s => s.Contains($"_{index}") || s.StartsWith("_1 = box")).ToArray();
        Assert.Equal(
        [
            "_1 = box [fn() -> i64; const 3_u64];",
            $"_{index} = const 0_u64;", $"(*_1)[_{index}] = fn size<i32>;",
            $"_{index} = const 1_u64;", $"(*_1)[_{index}] = fn size<i64>;",
            $"_{index} = const 2_u64;", $"(*_1)[_{index}] = fn size<u8>;",
        ], filled);

        // No instance was ever asked for: an empty array.
        result = Compiler.Compile(SizesModule(use: false), options);
        Assert.True(result.Success);
        Assert.Equal(0L, new Interpreter(result.Il!).Run("sizes"));
        Assert.Equal(["sizes"], result.Concrete!.Functions.Select(f => f.Name));
    }

    // ── Instantiation ──────────────────────────────────────────────

    [Fact]
    public void Each_instance_is_made_once_and_named_after_its_type_arguments()
    {
        var module = GenericsPrograms.ProgramModule();
        var concrete = Monomorphizer.Run(module, GenericsMode.Specialize);
        Assert.DoesNotContain(concrete.Functions, f => f.IsGeneric);
        Assert.Equal(concrete.Functions.Length, concrete.Functions.Select(f => f.Name).Distinct().Count());
        // Every instance remembers what it was made from.
        foreach (var function in concrete.Functions.Where(f => f.Name.Contains('<')))
        {
            Assert.NotNull(function.InstanceOf);
            Assert.Equal(function.Name[..function.Name.IndexOf('<')], module.Functions[function.InstanceOf!.Function].Name);
            Assert.Equal(function.Name, $"{module.Functions[function.InstanceOf.Function].Name}<{string.Join(", ", function.InstanceOf.Arguments.Select(a => IrPrinter.FormatType(a, concrete)))}>");
        }
        // Monomorphizing what is already concrete changes nothing.
        Assert.Equal(concrete.ToString(), Monomorphizer.Run(concrete, GenericsMode.Specialize).ToString());

        // Only what the roots reach is instantiated.
        int main = Array.FindIndex(module.Functions, f => f.Name == "main");
        var rooted = Monomorphizer.Run(module, GenericsMode.Specialize, new HashSet<int> { main });
        Assert.Equal("main", rooted.Functions[0].Name);
        Assert.True(rooted.Functions.Length <= concrete.Functions.Length);
        Assert.All(rooted.Functions, f => Assert.Contains(concrete.Functions, c => c.Name == f.Name));
        Assert.Equal(8L, new Interpreter(Compiler.Compile(module, new CompilationOptions { Generics = GenericsMode.Specialize }).Il!).Run("main"));
    }

    [Fact]
    public void Shareable_tells_which_generic_functions_run_as_one_copy_with_witnesses()
    {
        // identity<T>(x: T) -> T moves its argument: one copy serves every T. twice<T: numeric>(x) = x + x adds: per type.
        var identity = GenericsPrograms.GenericBuilder("identity", out var t, ("T", TypeConstraint.Any));
        int x = identity.Argument(t[0], "x");
        identity.Assign(FunctionBuilder.ReturnPlace, Move(x)).Return();
        var twice = GenericsPrograms.GenericBuilder("twice", out var u, ("T", TypeConstraint.Numeric));
        int y = twice.Argument(u[0], "y");
        twice.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(y), Copy(y))).Return();
        var kindBuilt = new FunctionBuilder("kind", I32);
        kindBuilt.Generic("T");
        kindBuilt.Assign(FunctionBuilder.ReturnPlace, Rvalue.TypeId(IrType.Param(0))).Return();
        var plain = new FunctionBuilder("plain", Unit);
        plain.Return();
        var module = new IrModule([], [identity.Build(), twice.Build(), kindBuilt.Build(), plain.Build()]);
        Assert.Equal([true, false, false, false], Monomorphizer.Shareable(module));

        // Shared: one `identity` whatever it is called with; specialized: one per type.
        var caller = new FunctionBuilder("caller", I32);
        int a = caller.Local(I32, "a");
        int wide = caller.Local(IrType.I64, "wide");
        int b1 = caller.NewBlock(), b2 = caller.NewBlock();
        caller.Call(0, [I32], [Int(5)], a, b1);
        caller.At(b1).Call(0, [IrType.I64], [Int(6, IrType.I64)], wide, b2);
        caller.At(b2).Assign(FunctionBuilder.ReturnPlace, Copy(a)).Return();
        var program = module with { Functions = [.. module.Functions, caller.Build()] };
        Assert.Equal(["plain", "caller", "identity"], Monomorphizer.Run(program, GenericsMode.Shared).Functions.Select(f => f.Name));
        Assert.Equal(["plain", "caller", "identity<i32>", "identity<i64>"], Monomorphizer.Run(program, GenericsMode.Specialize).Functions.Select(f => f.Name));
        Assert.Equal(5L, new Interpreter(Compiler.Compile(program, new CompilationOptions { Entry = "caller" }).Il!).Run("caller"));
    }
}

using System.Numerics;
using Larva.IR;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The interpreter at its edges: f128 and f256 arithmetic (computed in software), floats converted to integers,
/// what a host may pass and gets back, and the errors of a program or a host that goes wrong.
/// </summary>
public sealed class InterpreterEdgeTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64, F64 = IrType.F64, F128 = IrType.F128, F256 = IrType.F256;
    private static readonly FloatFormat Quad = FloatFormat.Quad, Octuple = FloatFormat.Octuple;

    private static Interpreter Vm(IrFunction[] functions, InterpreterOptions? options = null, StructDef[]? structs = null, GcConfig? gc = null)
    {
        var result = Compiler.Compile(new IrModule(structs ?? [], functions), new CompilationOptions { Entry = "", Gc = gc ?? GcConfig.Default });
        if (!result.Success)
            throw new InvalidOperationException(string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
        return new Interpreter(result.Il!, options: options);
    }

    private static IrFunction Binary(string name, BinaryOp op, IrType type, IrType? result = null)
    {
        var f = new FunctionBuilder(name, result ?? type);
        int a = f.Argument(type, "a"), b = f.Argument(type, "b");
        f.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(op, Copy(a), Copy(b))).Return();
        return f.Build();
    }

    private static IrFunction Cast(string name, IrType from, IrType to)
    {
        var f = new FunctionBuilder(name, to);
        int a = f.Argument(from, "a");
        f.Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(a), to)).Return();
        return f.Build();
    }

    private static Value Call(Interpreter vm, string name, params Value[] arguments) => vm.Call(vm.FunctionIndex(name), [], arguments);

    // ── Wide floats ────────────────────────────────────────────────

    private static readonly double[] Samples =
    [
        0.0, -0.0, 1.0, -1.0, 1.5, 0.1, -0.1, 3.0, 7.0, 1e300, -1e300, 5e-324, 123456.789, 2.5, -2.5, double.PositiveInfinity, double.NegativeInfinity, double.NaN,
    ];

    [Fact]
    public void F128_and_f256_arithmetic_is_correctly_rounded()
    {
        var arithmetic = new (BinaryOp Op, Func<BigInteger, BigInteger, FloatFormat, BigInteger> Exact)[]
        {
            (BinaryOp.Add, SoftFloat.Add), (BinaryOp.Sub, SoftFloat.Sub), (BinaryOp.Mul, SoftFloat.Mul), (BinaryOp.Div, SoftFloat.Div), (BinaryOp.Rem, SoftFloat.Rem),
        };
        var functions = new List<IrFunction>();
        foreach (var (op, _) in arithmetic)
        {
            functions.Add(Binary($"{op}_f128", op, F128));
            functions.Add(Binary($"{op}_f256", op, F256));
        }
        var negate = new FunctionBuilder("neg_f128", F128);
        int x = negate.Argument(F128, "x");
        negate.Assign(FunctionBuilder.ReturnPlace, Rvalue.Unary(UnaryOp.Neg, Copy(x))).Return();
        functions.Add(negate.Build());
        var vm = Vm([.. functions]);

        // Thirds and tenths: not exact in any binary format, so every operation rounds.
        var quads = Samples.Select(d => SoftFloat.FromDouble(d, Quad)).Append(SoftFloat.FromText("0.1", Quad)).Append(SoftFloat.Div(SoftFloat.FromInteger(1, Quad), SoftFloat.FromInteger(3, Quad), Quad)).ToArray();
        int wrong = 0;
        string first = "";
        foreach (var (op, exact) in arithmetic)
        {
            foreach (var a in quads)
            {
                foreach (var b in quads)
                {
                    var result = Call(vm, $"{op}_f128", Value.FromFloatBits(a, F128), Value.FromFloatBits(b, F128));
                    if ((result.Kind, result.Type, result.FloatBits) != (ValueKind.Float, F128, exact(a, b, Quad)) && wrong++ == 0)
                        first = $"{op}({a:x}, {b:x}) = {result.FloatBits:x}, not {exact(a, b, Quad):x}";
                    BigInteger wideA = SoftFloat.Convert(a, Quad, Octuple), wideB = SoftFloat.Convert(b, Quad, Octuple);
                    var wide = Call(vm, $"{op}_f256", Value.FromFloatBits(wideA, F256), Value.FromFloatBits(wideB, F256));
                    if (wide.FloatBits != exact(wideA, wideB, Octuple) && wrong++ == 0)
                        first = $"f256 {op}({wideA:x}, {wideB:x}) = {wide.FloatBits:x}";
                }
            }
        }
        Assert.True(wrong == 0, $"{wrong} wrong; first: {first}");

        // Known values: 1 / 3, and 1 + 2^-112 (the next f128 after 1).
        BigInteger one = BigInteger.Parse("3FFF", System.Globalization.NumberStyles.HexNumber) << 112, three = SoftFloat.FromInteger(3, Quad);
        Assert.Equal(BigInteger.Parse("3FFD5555555555555555555555555555", System.Globalization.NumberStyles.HexNumber), Call(vm, "Div_f128", Value.FromFloatBits(one, F128), Value.FromFloatBits(three, F128)).FloatBits);
        Assert.Equal(one + 1, Call(vm, "Add_f128", Value.FromFloatBits(one, F128), Value.FromFloatBits(BigInteger.Parse("3F8F", System.Globalization.NumberStyles.HexNumber) << 112, F128)).FloatBits);
        Assert.Equal(one | Quad.SignBit, Call(vm, "neg_f128", Value.FromFloatBits(one, F128)).FloatBits);
        Assert.Equal(Quad.Zero(true), Call(vm, "neg_f128", Value.FromFloatBits(Quad.Zero(false), F128)).FloatBits);
        // A host's double is widened exactly; the result comes back as the nearest double.
        Assert.Equal(3.75, vm.Run("Add_f128", 1.5, 2.25));
        Assert.Equal(1.0 / 3.0, vm.Run("Div_f128", 1.0, 3.0));
        Assert.Equal(-2.5, vm.Run("neg_f128", 2.5));
        Assert.Equal(6.0, vm.Run("Mul_f256", 2, 3)); // integers too
    }

    [Fact]
    public void F128_comparisons_follow_ieee_754()
    {
        var conditions = new (BinaryOp Op, Func<int?, bool> Holds)[]
        {
            (BinaryOp.Eq, o => o == 0), (BinaryOp.Ne, o => o != 0), (BinaryOp.Lt, o => o < 0), (BinaryOp.Le, o => o <= 0), (BinaryOp.Gt, o => o > 0), (BinaryOp.Ge, o => o >= 0),
        };
        var vm = Vm([.. conditions.Select(c => Binary($"{c.Op}_f128", c.Op, F128, IrType.Bool))]);
        var quads = Samples.Select(d => SoftFloat.FromDouble(d, Quad)).Append(SoftFloat.FromText("0.1", Quad)).ToArray();
        int wrong = 0;
        string first = "";
        foreach (var (op, holds) in conditions)
        {
            foreach (var a in quads)
            {
                foreach (var b in quads)
                {
                    bool expected = holds(SoftFloat.Compare(a, b, Quad)); // unordered (a NaN): only != holds
                    var result = Call(vm, $"{op}_f128", Value.FromFloatBits(a, F128), Value.FromFloatBits(b, F128));
                    if ((result.Kind != ValueKind.Bool || result.IsTrue != expected) && wrong++ == 0)
                        first = $"{op}({a:x}, {b:x}) = {result}";
                }
            }
        }
        Assert.True(wrong == 0, $"{wrong} wrong; first: {first}");
        // 0.1 as an f128 is not the f64 0.1 widened: it is the nearer one, a little less.
        Assert.Equal(true, vm.Run("Lt_f128", Value.FromFloatBits(SoftFloat.FromText("0.1", Quad), F128), 0.1));
        Assert.Equal(true, vm.Run("Eq_f128", 0.0, -0.0));
        Assert.Equal(false, vm.Run("Eq_f128", double.NaN, double.NaN));
        Assert.Equal(true, vm.Run("Ne_f128", double.NaN, 1.0));
    }

    [Fact]
    public void Wide_floats_convert_to_and_from_the_other_numbers()
    {
        var vm = Vm(
        [
            Cast("i64_to_f128", I64, F128), Cast("u128_to_f128", IrType.U128, F128), Cast("i256_to_f256", IrType.I256, F256),
            Cast("f128_to_i64", F128, I64), Cast("f128_to_u8", F128, IrType.U8), Cast("f128_to_i128", F128, IrType.I128), Cast("f256_to_u256", F256, IrType.U256),
            Cast("f128_to_f64", F128, F64), Cast("f64_to_f128", F64, F128), Cast("f128_to_f256", F128, F256), Cast("f256_to_f128", F256, F128), Cast("f128_to_f16", F128, IrType.F16),
        ]);
        BigInteger Bits(string name, Value argument) => Call(vm, name, argument).FloatBits;
        BigInteger Whole(string name, Value argument) => Call(vm, name, argument).Int;
        Value Q(BigInteger bits) => Value.FromFloatBits(bits, F128);

        foreach (long value in new[] { 0L, 1, -1, 42, long.MaxValue, long.MinValue, (1L << 53) + 1 })
            Assert.Equal(SoftFloat.FromInteger(value, Quad), Bits("i64_to_f128", Value.FromInt(value, I64)));
        // 2^113 + 1 does not fit f128's 113 bits: it rounds to even; 2^200 + 1 fits f256's 237.
        Assert.Equal(SoftFloat.FromInteger(BigInteger.Pow(2, 113), Quad), Bits("u128_to_f128", Value.FromInt(BigInteger.Pow(2, 113) + 1, IrType.U128)));
        Assert.Equal(SoftFloat.FromInteger(BigInteger.Pow(2, 128) - 1, Quad), Bits("u128_to_f128", Value.FromInt(BigInteger.Pow(2, 128) - 1, IrType.U128)));
        var big = -(BigInteger.Pow(2, 200) + 1);
        Assert.Equal(SoftFloat.FromInteger(big, Octuple), Bits("i256_to_f256", Value.FromInt(big, IrType.I256)));
        Assert.Equal(big, Whole("f256_to_u256", Value.FromFloatBits(SoftFloat.FromInteger(-big, Octuple), F256)) * -1);

        // To an integer: toward zero; out of range the nearest limit; NaN is 0.
        Assert.Equal(2, Whole("f128_to_i64", Q(SoftFloat.FromDouble(2.9, Quad))));
        Assert.Equal(-2, Whole("f128_to_i64", Q(SoftFloat.FromDouble(-2.9, Quad))));
        Assert.Equal(long.MaxValue, Whole("f128_to_i64", Q(SoftFloat.FromDouble(1e30, Quad))));
        Assert.Equal(long.MinValue, Whole("f128_to_i64", Q(SoftFloat.FromDouble(-1e30, Quad))));
        Assert.Equal(0, Whole("f128_to_i64", Q(Quad.NaN)));
        Assert.Equal(255, Whole("f128_to_u8", Q(SoftFloat.FromDouble(300.5, Quad))));
        Assert.Equal(0, Whole("f128_to_u8", Q(SoftFloat.FromDouble(-3.0, Quad))));
        Assert.Equal(200, Whole("f128_to_u8", Q(SoftFloat.FromDouble(200.99, Quad))));
        Assert.Equal(BigInteger.Pow(2, 100) + 1, Whole("f128_to_i128", Q(SoftFloat.FromInteger(BigInteger.Pow(2, 100) + 1, Quad))));
        Assert.Equal(BigInteger.Pow(2, 127) - 1, Whole("f128_to_i128", Q(SoftFloat.FromDouble(1e300, Quad))));
        Assert.Equal(0, Whole("f256_to_u256", Value.FromFloatBits(SoftFloat.FromDouble(-1e300, Octuple), F256)));

        // Between floats: narrowing rounds once, widening is exact, the specials stay.
        foreach (double d in Samples)
        {
            var quad = SoftFloat.FromDouble(d, Quad);
            Assert.Equal(quad, Bits("f64_to_f128", Value.FromFloat(d, F64)));
            Assert.Equal(double.IsNaN(d) ? F64NaN : BitConverter.DoubleToInt64Bits(d), BitConverter.DoubleToInt64Bits(Call(vm, "f128_to_f64", Q(quad)).Float));
            Assert.Equal(SoftFloat.Convert(quad, Quad, Octuple), Bits("f128_to_f256", Q(quad)));
            Assert.Equal(quad, Bits("f256_to_f128", Value.FromFloatBits(SoftFloat.Convert(quad, Quad, Octuple), F256)));
        }
        var third = SoftFloat.Div(SoftFloat.FromInteger(1, Quad), SoftFloat.FromInteger(3, Quad), Quad);
        Assert.Equal(1.0 / 3.0, Call(vm, "f128_to_f64", Q(third)).Float);
        Assert.Equal((double)(Half)(1.0 / 3.0), Call(vm, "f128_to_f16", Q(third)).Float);
        Assert.Equal(double.PositiveInfinity, Call(vm, "f128_to_f64", Q(SoftFloat.FromText("1e400", Quad))).Float);
    }

    private static readonly long F64NaN = BitConverter.DoubleToInt64Bits(BitConverter.UInt64BitsToDouble(0x7FF8000000000000));

    [Fact]
    public void A_wide_infinity_converts_to_the_limit_of_the_integer_type()
    {
        var vm = Vm([Cast("f128_to_i64", F128, I64), Cast("f256_to_u8", F256, IrType.U8), Cast("f64_to_i64", F64, I64)]);
        Assert.Equal(long.MaxValue, vm.Run("f64_to_i64", double.PositiveInfinity)); // what the narrow floats do
        Assert.Equal(long.MaxValue, Call(vm, "f128_to_i64", Value.FromFloatBits(Quad.Infinity(false), F128)).Int);
        Assert.Equal(long.MinValue, Call(vm, "f128_to_i64", Value.FromFloatBits(Quad.Infinity(true), F128)).Int);
        Assert.Equal(255, Call(vm, "f256_to_u8", Value.FromFloatBits(Octuple.Infinity(false), F256)).Int);
        Assert.Equal(0, Call(vm, "f256_to_u8", Value.FromFloatBits(Octuple.Infinity(true), F256)).Int);
    }

    [Fact]
    public void Floats_convert_to_integers_by_truncation_saturating_at_the_limits()
    {
        var vm = Vm(
        [
            Cast("to_i32", F64, I32), Cast("to_u8", F64, IrType.U8), Cast("to_i64", F64, I64), Cast("to_u64", F64, IrType.U64),
            Cast("to_i128", F64, IrType.I128), Cast("to_u128", F64, IrType.U128), Cast("f32_to_i128", IrType.F32, IrType.I128),
        ]);
        BigInteger max128 = BigInteger.Pow(2, 127) - 1, min128 = -BigInteger.Pow(2, 127), umax128 = BigInteger.Pow(2, 128) - 1;
        var cases = new (string Name, double Value, object Expected)[]
        {
            ("to_i32", 2.9, 2L), ("to_i32", -2.9, -2L), ("to_i32", 3e9, (long)int.MaxValue), ("to_i32", -3e9, (long)int.MinValue), ("to_i32", double.NaN, 0L),
            ("to_i32", double.PositiveInfinity, (long)int.MaxValue), ("to_i32", double.NegativeInfinity, (long)int.MinValue),
            ("to_u8", 255.9, 255UL), ("to_u8", 256.0, 255UL), ("to_u8", -0.9, 0UL), ("to_u8", -5.0, 0UL), ("to_u8", double.NaN, 0UL),
            ("to_i64", 9.3e18, long.MaxValue), ("to_i64", -9.3e18, long.MinValue), ("to_i64", 9007199254740993.0, 9007199254740992L), ("to_i64", double.NaN, 0L),
            ("to_u64", 1.9e19, ulong.MaxValue), ("to_u64", -1.0, 0UL), ("to_u64", 1.8e19, 18000000000000000000UL), ("to_u64", double.PositiveInfinity, ulong.MaxValue),
            ("to_i128", 1e30, new BigInteger(1e30)), ("to_i128", -1.5, BigInteger.MinusOne), ("to_i128", 1e39, max128), ("to_i128", -1e39, min128),
            ("to_i128", double.NaN, BigInteger.Zero), ("to_i128", double.PositiveInfinity, max128), ("to_i128", double.NegativeInfinity, min128),
            ("to_u128", 1e39, umax128), ("to_u128", -1e30, BigInteger.Zero), ("to_u128", double.PositiveInfinity, umax128), ("to_u128", double.NegativeInfinity, BigInteger.Zero), ("to_u128", double.NaN, BigInteger.Zero),
            ("f32_to_i128", double.PositiveInfinity, max128), ("f32_to_i128", double.NaN, BigInteger.Zero), ("f32_to_i128", 16777216.0, new BigInteger(16777216)),
        };
        foreach (var (name, value, expected) in cases)
            Assert.True(Equals(expected, vm.Run(name, value)), $"{name}({value:R}) = {vm.Run(name, value)}, not {expected}");
    }

    // ── Unsigned constants ─────────────────────────────────────────

    [Fact]
    public void A_u64_constant_from_2_pow_63_is_unsigned_in_division_shifts_and_comparisons()
    {
        var U64 = IrType.U64;
        const ulong Big = 18446744073709551613UL; // 2^64 - 3
        IrFunction WithConstant(string name, BinaryOp op, IrType result)
        {
            var f = new FunctionBuilder(name, result);
            int b = f.Argument(U64, "b");
            f.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(op, Const(Big, U64), Copy(b))).Return();
            return f.Build();
        }
        var vm = Vm([WithConstant("rem", BinaryOp.Rem, U64), WithConstant("div", BinaryOp.Div, U64), WithConstant("shr", BinaryOp.Shr, U64),
            WithConstant("lt", BinaryOp.Lt, IrType.Bool)]);
        Value Of(ulong value) => Value.FromInt((BigInteger)value, U64);
        Assert.Equal(Of(Big % 18446744073709551607UL), Call(vm, "rem", Of(18446744073709551607UL)));
        Assert.Equal(Of(Big / 3), Call(vm, "div", Of(3)));
        Assert.Equal(Of(Big >> 60), Call(vm, "shr", Of(60)));
        Assert.Equal(Value.FromBool(false), Call(vm, "lt", Of(5)));
    }

    [Fact]
    public void An_operation_on_constants_alone_has_their_type()
    {
        // fn xor_shl() -> u16 { let t = 65528 ^ 47402; t << 65531 }  (the amount wraps at 16 bits: << 11)
        var U16 = IrType.U16;
        var f = new FunctionBuilder("xor_shl", U16);
        int t = f.Local(U16, "t");
        f.Assign(t, Rvalue.Binary(BinaryOp.Xor, Int(65528, U16), Int(47402, U16)))
         .Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Shl, Copy(t), Int(65531, U16))).Return();
        // fn not_ge() -> bool { let n = ~17u32; n >= 2812282090 }  (~17 is 4294967278 as a u32, not -18)
        var g = new FunctionBuilder("not_ge", IrType.Bool);
        int n = g.Local(IrType.U32, "n");
        g.Assign(n, Rvalue.Unary(UnaryOp.Not, Int(17, IrType.U32)))
         .Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Ge, Copy(n), Int(2812282090, IrType.U32))).Return();
        var vm = Vm([f.Build(), g.Build()]);
        Assert.Equal(Value.FromInt(36864, U16), Call(vm, "xor_shl"));
        Assert.Equal(Value.FromBool(true), Call(vm, "not_ge"));
    }

    // ── What a host passes and gets back ───────────────────────────

    [Fact]
    public void A_host_passes_numbers_structs_and_values_and_gets_net_values_back()
    {
        var point = IrType.Struct(0);
        var swap = new FunctionBuilder("swap", point);
        int p = swap.Argument(point, "p");
        swap.Assign(FunctionBuilder.ReturnPlace.Field(0), Copy(new Place(p).Field(1))).Assign(FunctionBuilder.ReturnPlace.Field(1), Copy(new Place(p).Field(0))).Return();
        var half = new FunctionBuilder("half", IrType.F32);
        int h = half.Argument(IrType.F32, "x");
        half.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Div, Copy(h), Float32(2f))).Return();
        var not = new FunctionBuilder("not", IrType.Bool);
        int flag = not.Argument(IrType.Bool, "flag");
        not.Assign(FunctionBuilder.ReturnPlace, Rvalue.Unary(UnaryOp.Not, Copy(flag))).Return();
        var nothing = new FunctionBuilder("nothing", Unit);
        nothing.Return();
        var address = new FunctionBuilder("address", IrType.Ref(IrType.ArrayOf(IrType.U16)));
        address.Assign(FunctionBuilder.ReturnPlace, Rvalue.Static(0)).Return();
        var wide = new FunctionBuilder("wide", IrType.U128);
        int w = wide.Argument(IrType.U128, "w");
        wide.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(w), Operand.Int(1, IrType.U128))).Return();
        var result = Compiler.Compile(new IrModule([new StructDef("Point", I32, I32)], [swap.Build(), half.Build(), not.Build(), nothing.Build(), address.Build(), wide.Build()])
        {
            Data = [new StaticData(IrType.U16, [72, 105])],
        }, new CompilationOptions { Entry = "" });
        var vm = new Interpreter(result.Il!);

        // A struct as its bytes (little-endian fields), back as a copy of its bytes.
        var swapped = Assert.IsType<byte[]>(vm.Run("swap", new byte[] { 1, 0, 0, 0, 0xFE, 0xFF, 0xFF, 0xFF }));
        Assert.Equal([0xFE, 0xFF, 0xFF, 0xFF, 1, 0, 0, 0], swapped);
        Assert.Equal(swapped, Assert.IsType<byte[]>(vm.Run("swap", Value.FromStruct([1, 0, 0, 0, 0xFE, 0xFF, 0xFF, 0xFF], point))));
        Assert.Equal(0.75, vm.Run("half", 1.5f));       // a float is an f32
        Assert.Equal(false, vm.Run("not", true));
        Assert.Null(vm.Run("nothing"));                 // unit
        Assert.Equal(BigInteger.Pow(2, 100) + 1, vm.Run("wide", BigInteger.Pow(2, 100)));
        Assert.Equal(new BigInteger(8), vm.Run("wide", 7UL));
        // A pointer comes back as its packed address (allocation, offset): the same static array each time.
        ulong packed = Assert.IsType<ulong>(vm.Run("address"));
        Assert.NotEqual(0UL, packed >> 32);
        Assert.Equal(packed, vm.Run("address"));

        Assert.Equal("cannot pass a String to the interpreter", Assert.Throws<VmException>(() => vm.Run("not", "true")).Message);
        Assert.Equal("no function `missing`", Assert.Throws<VmException>(() => vm.Run("missing")).Message);
        Assert.Equal("`not` takes 0 witness(es) and 1 argument(s)", Assert.Throws<VmException>(() => vm.Run("not")).Message);
        Assert.Equal("`not` takes 0 witness(es) and 1 argument(s)", Assert.Throws<VmException>(() => vm.Run("not", true, false)).Message);
        Assert.Equal("`nothing` takes 0 witness(es) and 0 argument(s)", Assert.Throws<VmException>(() => vm.Call(vm.FunctionIndex("nothing"), [I32], [])).Message);
        Assert.Equal(0, vm.Heap.Live.Count(a => a.Kind != AllocationKind.Static));
    }

    // ── Programs that go wrong ─────────────────────────────────────

    [Fact]
    public void A_program_that_does_not_stop_is_stopped_at_its_limits()
    {
        // fn spin() { loop {} }   fn down(n: i32) -> i32 { down(n + 1) }
        var spin = new FunctionBuilder("spin", Unit);
        int again = spin.NewBlock();
        spin.Goto(again);
        spin.At(again).Goto(again);
        var down = new FunctionBuilder("down", I32);
        int n = down.Argument(I32, "n");
        int next = down.Local(I32, "next");
        int done = down.NewBlock();
        down.Assign(next, Rvalue.Binary(BinaryOp.Add, Copy(n), Operand.Int(1))).Call(1, [Copy(next)], FunctionBuilder.ReturnPlace, done);
        down.At(done).Return();

        var spinning = Vm([spin.Build(), down.Build()], new InterpreterOptions { StepLimit = 10_000 });
        Assert.Equal("step limit reached in `spin`", Assert.Throws<VmException>(() => spinning.Run("spin")).Message);
        Assert.Equal(10_001, spinning.Stats.Steps);
        // The limit is on the interpreter's whole life: nothing more runs on this one.
        Assert.Equal("step limit reached in `down`", Assert.Throws<VmException>(() => spinning.Run("down", 0)).Message);

        var vm = Vm([spin.Build(), down.Build()], new InterpreterOptions { MaxCallDepth = 50 });
        Assert.Equal("call depth limit of 50 frames reached calling `down` (stack overflow)", Assert.Throws<VmException>(() => vm.Run("down", 0)).Message);
        // The frames of the failed runs are released: the interpreter runs again.
        Assert.Equal(0, vm.Heap.Live.Count());
        Assert.Equal("call depth limit of 50 frames reached calling `down` (stack overflow)", Assert.Throws<VmException>(() => vm.Run("down", 0)).Message);
    }

    [Fact]
    public void Null_handles_traps_and_exceptions_stop_the_program_with_their_reason()
    {
        var point = IrType.Struct(0);
        var handle = IrType.Gc(point);
        // fn unwrap_null() -> i32 { let maybe: ?gc Point = zeroed; (unwrap maybe).x }
        var unwrap = new FunctionBuilder("unwrap_null", I32);
        int maybe = unwrap.Local(new OptionalType(handle), "maybe");
        int some = unwrap.Local(handle, "some");
        unwrap.Assign(maybe, Rvalue.Zero(new OptionalType(handle)))
              .Assign(some, Rvalue.Unwrap(Copy(maybe)))
              .Assign(FunctionBuilder.ReturnPlace, Copy(new Place(some).Deref().Field(0))).Return();
        // fn is_null() -> bool { let maybe: ?gc Point = zeroed; maybe is null }
        var isNull = new FunctionBuilder("is_null", IrType.Bool);
        int empty = isNull.Local(new OptionalType(handle), "maybe");
        isNull.Assign(empty, Rvalue.Zero(new OptionalType(handle))).Assign(FunctionBuilder.ReturnPlace, Rvalue.IsNull(empty)).Return();
        // fn wrapped() -> i32 { let p = gc Point { 4, 5 }; let maybe = wrap p; if maybe is null { 0 } else { (unwrap maybe).y } }
        var wrapped = new FunctionBuilder("wrapped", I32);
        int value = wrapped.Local(point, "value", mutable: true), made = wrapped.Local(handle, "made"), held = wrapped.Local(new OptionalType(handle), "held");
        int none = wrapped.Local(IrType.Bool, "none"), got = wrapped.Local(handle, "got");
        int absent = wrapped.NewBlock(), present = wrapped.NewBlock();
        wrapped.Assign(new Place(value).Field(0), Operand.Int(4)).Assign(new Place(value).Field(1), Operand.Int(5))
               .Assign(made, Rvalue.Gc(Move(value)))
               .Assign(held, Rvalue.Wrap(Copy(made)))
               .Assign(none, Rvalue.IsNull(held))
               .If(Copy(none), absent, present);
        wrapped.At(absent).Assign(FunctionBuilder.ReturnPlace, Operand.Int(0)).Return();
        wrapped.At(present).Assign(got, Rvalue.Unwrap(Copy(held))).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(got).Deref().Field(1))).Return();
        // fn thrower() -> i32 { throw 42 }      fn catcher() -> i32 { thrower() catch e: i32 => e + 1 }
        var thrower = new FunctionBuilder("thrower", I32);
        thrower.Throw(Operand.Int(42));
        var catcher = new FunctionBuilder("catcher", I32);
        int caught = catcher.Local(I32, "caught", mutable: true);
        int normal = catcher.NewBlock(), handler = catcher.NewBlock();
        catcher.Call(3, [], [], FunctionBuilder.ReturnPlace, normal, [new CatchClause(I32, handler)]);
        catcher.At(normal).Return();
        catcher.At(handler).Assign(caught, Rvalue.Caught).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(caught), Operand.Int(1))).Return();
        // fn divide(a: i32, b: i32) -> i32 { a / b }
        var vm = Vm([unwrap.Build(), isNull.Build(), wrapped.Build(), thrower.Build(), catcher.Build(), Binary("divide", BinaryOp.Div, I32), Binary("remainder", BinaryOp.Rem, I32)],
            structs: [new StructDef("Point", I32, I32)]);

        Assert.Equal("null reference: a `?` value was used without a value", Assert.Throws<VmException>(() => vm.Run("unwrap_null")).Message);
        Assert.Equal(true, vm.Run("is_null"));
        Assert.Equal(5L, vm.Run("wrapped"));
        // An exception nothing catches reaches the host with its value; caught, the program goes on.
        var unhandled = Assert.Throws<UnhandledException>(() => vm.Run("thrower"));
        Assert.Equal((ValueKind.Int, new BigInteger(42)), (unhandled.Value.Kind, unhandled.Value.Int));
        Assert.StartsWith("unhandled exception: ", unhandled.Message);
        Assert.Equal(43L, vm.Run("catcher"));
        Assert.Equal(3L, vm.Run("divide", 7, 2));
        Assert.Equal(-3L, vm.Run("divide", -7, 2));
        Assert.Equal(-1L, vm.Run("remainder", -7, 2));
        Assert.IsAssignableFrom<VmException>(Record.Exception(() => vm.Run("divide", 1, 0)));
        Assert.IsAssignableFrom<VmException>(Record.Exception(() => vm.Run("remainder", 1, 0)));
    }
}

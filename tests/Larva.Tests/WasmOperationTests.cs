using System.Numerics;
using Larva.IR;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The WebAssembly back end against the interpreter: each program prints what its operations give, and the module run by
/// Node must print what the VM prints (the VM is the reference). Operation by operation and type by type: integers of
/// every width, 128-bit integers, floats, conversions, comparisons, shifts and division.
/// </summary>
public sealed class WasmOperationTests : WasmVmTest
{
    private static readonly IrType[] Integers = [IrType.I8, IrType.I16, IrType.I32, IrType.I64, IrType.U8, IrType.U16, IrType.U32, IrType.U64];

    /// <summary>
    /// Add, Sub, Mul, And, Or, Xor, the six comparisons, Neg and Not on every width, signed and unsigned, at the edges
    /// (0, 1, the limits): results wrap to the type's width and compare by its signedness.
    /// </summary>
    [Fact]
    public void Integer_arithmetic_and_comparisons_at_every_width()
    {
        var f = new FunctionBuilder("main", IrType.Unit);
        int prints = 0;
        foreach (var type in Integers)
        {
            int a = f.Local(type, "a", mutable: true), b = f.Local(type, "b", mutable: true), r = f.Local(type, "r", mutable: true), c = f.Local(IrType.Bool, "c", mutable: true);
            var values = Edges(type);
            foreach (var x in values)
            {
                f.Assign(a, Int(x, type));
                foreach (var op in new[] { UnaryOp.Neg, UnaryOp.Not })
                {
                    if (op == UnaryOp.Neg && !type.IsSigned)
                        continue;
                    f.Assign(r, Rvalue.Unary(op, Copy(a)));
                    Show(f, Copy(r), type);
                    prints++;
                }
                foreach (var y in values)
                {
                    f.Assign(b, Int(y, type));
                    foreach (var op in new[] { BinaryOp.Add, BinaryOp.Sub, BinaryOp.Mul, BinaryOp.And, BinaryOp.Or, BinaryOp.Xor })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        Show(f, Copy(r), type);
                        prints++;
                    }
                    foreach (var op in new[] { BinaryOp.Eq, BinaryOp.Ne, BinaryOp.Lt, BinaryOp.Le, BinaryOp.Gt, BinaryOp.Ge })
                    {
                        f.Assign(c, Rvalue.Binary(op, Copy(a), Copy(b)));
                        Show(f, Copy(c), IrType.Bool);
                        prints++;
                    }
                }
            }
        }
        f.Return();
        var lines = Same("integers", new IrModule([], [f.Build()]) { Name = "integers" });
        Check($"{prints} results were printed", lines.Length == prints, lines.Length.ToString());
    }

    /// <summary>
    /// Division and remainder: truncating for signed types (the remainder has the dividend's sign), unsigned for unsigned
    /// ones, and MIN / -1 wraps to MIN with remainder 0 instead of trapping.
    /// </summary>
    [Fact]
    public void Integer_division_and_remainder_at_every_width()
    {
        var f = new FunctionBuilder("main", IrType.Unit);
        foreach (var type in Integers)
        {
            int a = f.Local(type, "a", mutable: true), b = f.Local(type, "b", mutable: true), r = f.Local(type, "r", mutable: true);
            foreach (var x in Edges(type).Append(7).Append(100))
            {
                f.Assign(a, Int(x, type));
                foreach (var y in Edges(type).Append(7).Append(3).Where(y => !y.IsZero))
                {
                    f.Assign(b, Int(y, type));
                    foreach (var op in new[] { BinaryOp.Div, BinaryOp.Rem })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        Show(f, Copy(r), type);
                    }
                }
            }
        }
        f.Return();
        var lines = Same("division", new IrModule([], [f.Build()]) { Name = "division" });
        Check("results were printed", lines.Length > 500, lines.Length.ToString());
    }

    /// <summary>Shifts: the count is taken modulo the width; a right shift is arithmetic for signed types, logical for unsigned ones.</summary>
    [Fact]
    public void Shifts_at_every_width()
    {
        var f = new FunctionBuilder("main", IrType.Unit);
        foreach (var type in Integers)
        {
            int bits = type.BitWidth!.Value;
            int a = f.Local(type, "a", mutable: true), b = f.Local(type, "b", mutable: true), r = f.Local(type, "r", mutable: true);
            foreach (var x in Edges(type).Append(5))
            {
                f.Assign(a, Int(x, type));
                foreach (int count in new[] { 0, 1, 3, bits - 1 })
                {
                    f.Assign(b, Int(count, type));
                    foreach (var op in new[] { BinaryOp.Shl, BinaryOp.Shr })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        Show(f, Copy(r), type);
                    }
                }
            }
        }
        f.Return();
        var lines = Same("shifts", new IrModule([], [f.Build()]) { Name = "shifts" });
        Check("results were printed", lines.Length > 300, lines.Length.ToString());
        // 5 as i8: 5 << 7 = -128 (wraps), -128 >> 7 = -1 (arithmetic); as u8, 128 >> 7 = 1 (logical).
        var g = new FunctionBuilder("main", IrType.Unit);
        int s = g.Local(IrType.I8, "s", mutable: true), u = g.Local(IrType.U8, "u", mutable: true);
        g.Assign(s, Int(5, IrType.I8)).Assign(s, Rvalue.Binary(BinaryOp.Shl, Copy(s), Int(7, IrType.I8)));
        Show(g, Copy(s), IrType.I8);
        g.Assign(s, Rvalue.Binary(BinaryOp.Shr, Copy(s), Int(7, IrType.I8)));
        Show(g, Copy(s), IrType.I8);
        g.Assign(u, Int(128, IrType.U8)).Assign(u, Rvalue.Binary(BinaryOp.Shr, Copy(u), Int(7, IrType.U8)));
        Show(g, Copy(u), IrType.U8);
        g.Return();
        lines = Same("shift edges", new IrModule([], [g.Build()]) { Name = "shiftedges" });
        Check("5i8 << 7 = -128, >> 7 = -1; 128u8 >> 7 = 1", lines.SequenceEqual(["-128", "-1", "1"]), string.Join(" ", lines));
    }

    /// <summary>A zero divisor is a panic (exit code 101, "division by zero"), signed or not, as the VM's error is.</summary>
    [Fact]
    public void Division_by_zero_panics()
    {
        foreach (var (type, op) in new[] { (IrType.I32, BinaryOp.Div), (IrType.U64, BinaryOp.Rem), (IrType.I64, BinaryOp.Rem), (IrType.U8, BinaryOp.Div) })
        {
            var f = new FunctionBuilder("main", IrType.Unit);
            int a = f.Local(type, "a", mutable: true), b = f.Local(type, "b", mutable: true);
            f.Assign(a, Int(7, type)).Assign(b, Int(0, type));
            Show(f, Copy(a), type);
            f.Assign(a, Rvalue.Binary(op, Copy(a), Copy(b)));
            Show(f, Copy(a), type);
            f.Return();
            Panics($"{type} {op} 0", new IrModule([], [f.Build()]) { Name = "zero" }, "division by zero", ["7"]);
        }
    }

    /// <summary>
    /// f32 and f64: the four operations, the six comparisons (false with NaN, but for !=) and negation (the sign bit, so
    /// -0.0 and -NaN too), on finite values, infinities, zeros and NaN, compared bit for bit.
    /// </summary>
    [Fact]
    public void Float_arithmetic_and_comparisons()
    {
        double[] values = [0.0, -0.0, 1.5, -2.25, 0.1, 1e300, 1e-300, 3.0, double.PositiveInfinity, double.NegativeInfinity, double.NaN];
        var f = new FunctionBuilder("main", IrType.Unit);
        int a = f.Local(IrType.F64, "a", mutable: true), b = f.Local(IrType.F64, "b", mutable: true), r = f.Local(IrType.F64, "r", mutable: true);
        int sa = f.Local(IrType.F32, "sa", mutable: true), sb = f.Local(IrType.F32, "sb", mutable: true), sr = f.Local(IrType.F32, "sr", mutable: true);
        int c = f.Local(IrType.Bool, "c", mutable: true);
        foreach (double x in values)
        {
            f.Assign(a, Float(x)).Assign(sa, Float32((float)x));
            f.Assign(r, Rvalue.Unary(UnaryOp.Neg, Copy(a))).Assign(sr, Rvalue.Unary(UnaryOp.Neg, Copy(sa)));
            Show(f, Copy(r), IrType.F64);
            Show(f, Copy(sr), IrType.F32);
            foreach (double y in values)
            {
                f.Assign(b, Float(y)).Assign(sb, Float32((float)y));
                foreach (var op in new[] { BinaryOp.Add, BinaryOp.Sub, BinaryOp.Mul, BinaryOp.Div })
                {
                    f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b))).Assign(sr, Rvalue.Binary(op, Copy(sa), Copy(sb)));
                    // A NaN's sign and payload are the machine's: printed as "nan".
                    ShowFloat(f, Copy(r), IrType.F64);
                    ShowFloat(f, Copy(sr), IrType.F32);
                }
                foreach (var op in new[] { BinaryOp.Eq, BinaryOp.Ne, BinaryOp.Lt, BinaryOp.Le, BinaryOp.Gt, BinaryOp.Ge })
                {
                    f.Assign(c, Rvalue.Binary(op, Copy(a), Copy(b)));
                    Show(f, Copy(c), IrType.Bool);
                    f.Assign(c, Rvalue.Binary(op, Copy(sa), Copy(sb)));
                    Show(f, Copy(c), IrType.Bool);
                }
            }
        }
        f.Return();
        var lines = Same("floats", new IrModule([], [f.Build()]) { Name = "floats" });
        Check("results were printed", lines.Length == values.Length * (2 + values.Length * 20), lines.Length.ToString());
    }

    /// <summary>
    /// Conversions between integers (truncate, then extend by the source's sign), from integers to floats (u64 unsigned),
    /// between the two floats, and to bool (non-zero; true for NaN).
    /// </summary>
    [Fact]
    public void Numeric_conversions()
    {
        var f = new FunctionBuilder("main", IrType.Unit);
        int prints = 0;
        foreach (var from in Integers)
        {
            int a = f.Local(from, "a", mutable: true);
            foreach (var x in Edges(from).Append(77))
            {
                f.Assign(a, Int(x, from));
                foreach (var to in Integers)
                {
                    int r = f.Temp(to);
                    f.Assign(r, Rvalue.Cast(Copy(a), to));
                    Show(f, Copy(r), to);
                    prints++;
                }
                int flag = f.Temp(IrType.Bool);
                f.Assign(flag, Rvalue.Cast(Copy(a), IrType.Bool));
                Show(f, Copy(flag), IrType.Bool);
                prints++;
                if (BigInteger.Abs(x) > 1L << 24)
                    continue; // exact in both floats; the larger ones are in Large_integers_to_floats_round_to_nearest
                int d = f.Temp(IrType.F64), s = f.Temp(IrType.F32);
                f.Assign(d, Rvalue.Cast(Copy(a), IrType.F64)).Assign(s, Rvalue.Cast(Copy(a), IrType.F32));
                Show(f, Copy(d), IrType.F64);
                Show(f, Copy(s), IrType.F32);
                prints += 2;
            }
        }
        int x64 = f.Local(IrType.F64, "x", mutable: true), x32 = f.Local(IrType.F32, "y", mutable: true), truth = f.Local(IrType.Bool, "t", mutable: true);
        foreach (double x in new[] { 0.0, -0.0, 0.1, -3.75, 1e40, 1e-50, double.PositiveInfinity, double.NaN })
        {
            int narrowed = f.Temp(IrType.F32), widened = f.Temp(IrType.F64);
            f.Assign(x64, Float(x)).Assign(x32, Float32((float)x))
             .Assign(narrowed, Rvalue.Cast(Copy(x64), IrType.F32)).Assign(widened, Rvalue.Cast(Copy(x32), IrType.F64));
            ShowFloat(f, Copy(narrowed), IrType.F32);
            ShowFloat(f, Copy(widened), IrType.F64);
            f.Assign(truth, Rvalue.Cast(Copy(x64), IrType.Bool));
            Show(f, Copy(truth), IrType.Bool);
            f.Assign(truth, Rvalue.Cast(Copy(x32), IrType.Bool));
            Show(f, Copy(truth), IrType.Bool);
            prints += 4;
        }
        // A bool to every integer, and bool operations.
        foreach (bool value in new[] { false, true })
        {
            f.Assign(truth, Bool(value));
            foreach (var to in Integers)
            {
                int r = f.Temp(to);
                f.Assign(r, Rvalue.Cast(Copy(truth), to));
                Show(f, Copy(r), to);
                prints++;
            }
            int not = f.Temp(IrType.Bool);
            f.Assign(not, Rvalue.Unary(UnaryOp.Not, Copy(truth)));
            Show(f, Copy(not), IrType.Bool);
            prints++;
        }
        f.Return();
        var lines = Same("conversions", new IrModule([], [f.Build()]) { Name = "conversions" });
        Check($"{prints} results were printed", lines.Length == prints, lines.Length.ToString());
    }

    private static readonly long[] LargeIntegers = [long.MaxValue, long.MaxValue - 1, long.MinValue, long.MinValue + 1, (1L << 53) + 1, (1L << 53) + 3, -(1L << 53) - 1, (1L << 24) + 1, (1L << 24) + 3, 123456789012345678];

    private static IrModule LargeIntegersToFloats()
    {
        var f = new FunctionBuilder("main", IrType.Unit);
        int a = f.Local(IrType.I64, "a", mutable: true), u = f.Local(IrType.U64, "u", mutable: true);
        foreach (long x in LargeIntegers)
        {
            int d = f.Temp(IrType.F64), s = f.Temp(IrType.F32), ud = f.Temp(IrType.F64), us = f.Temp(IrType.F32);
            f.Assign(a, Int(x, IrType.I64)).Assign(u, Int((ulong)x, IrType.U64))
             .Assign(d, Rvalue.Cast(Copy(a), IrType.F64)).Assign(s, Rvalue.Cast(Copy(a), IrType.F32))
             .Assign(ud, Rvalue.Cast(Copy(u), IrType.F64)).Assign(us, Rvalue.Cast(Copy(u), IrType.F32));
            Show(f, Copy(d), IrType.F64);
            Show(f, Copy(s), IrType.F32);
            Show(f, Copy(ud), IrType.F64);
            Show(f, Copy(us), IrType.F32);
        }
        f.Return();
        return new IrModule([], [f.Build()]) { Name = "large" };
    }

    private static string[] LargeIntegersAsFloats() => [.. LargeIntegers.SelectMany(x => new[] { (double)x, (float)x, (double)(ulong)x, (float)(ulong)x })
        .Select(d => BitConverter.DoubleToInt64Bits(d).ToString())];

    /// <summary>
    /// An integer a float cannot hold exactly (past 2^53 for a double, 2^24 for a single) rounds to the nearest float, ties
    /// to even (IEEE 754, what the processor and LLVM do): i64 and u64 to f64 and f32.
    /// </summary>
    [Fact]
    public void Large_integers_to_floats_round_to_nearest()
    {
        var (exit, output, errors) = WasmTests.Node(LargeIntegersToFloats());
        Check("the module is valid and runs", exit == 0, errors);
        var expected = LargeIntegersAsFloats();
        Check("i64 and u64 to f64 and f32 round to nearest (i64 max → 2^63)", WasmTests.Lines(output).SequenceEqual(expected), Difference(WasmTests.Lines(output), expected));
    }

    /// <summary>The VM is the reference: it must round the same integers the same way.</summary>
    [Fact]
    public void Large_integers_to_floats_round_to_nearest_in_the_vm()
    {
        var expected = LargeIntegersAsFloats();
        var lines = WasmTests.Lines(Vm(LargeIntegersToFloats()));
        Check("i64 and u64 to f64 and f32 round to nearest", lines.SequenceEqual(expected), Difference(lines, expected));
    }

    // ── 128-bit integers ───────────────────────────────────────────

    private static readonly BigInteger[] WideValues =
    [
        0, 1, -1, 2, 1000, ulong.MaxValue, (BigInteger)ulong.MaxValue + 1, long.MaxValue, long.MinValue, BigInteger.Pow(2, 100) + 12345, -BigInteger.Pow(2, 100) - 7,
        BigInteger.Pow(2, 127) - 1, -BigInteger.Pow(2, 127), (BigInteger)0x1234_5678_9ABC_DEF0 << 64 | 0x0FED_CBA9_8765_4321,
    ];

    /// <summary>
    /// i128 and u128 (two 64-bit halves): Add and Sub with the carry between the halves, Mul (its low 128 bits), And, Or,
    /// Xor, Neg and Not, the six comparisons by signedness, and constants. Each result is compared with the exact one
    /// (computed here), and its low half printed.
    /// </summary>
    [Fact]
    public void Wide_integer_arithmetic_and_comparisons()
    {
        foreach (var type in new[] { IrType.I128, IrType.U128 })
        {
            var f = new FunctionBuilder("main", IrType.Unit);
            int a = f.Local(type, "a", mutable: true), b = f.Local(type, "b", mutable: true), r = f.Local(type, "r", mutable: true), c = f.Local(IrType.Bool, "c", mutable: true);
            int expected = 0;
            void Result(BigInteger exact)
            {
                // The result is the exact one (true), and its low 64 bits.
                f.Assign(c, Rvalue.Binary(BinaryOp.Eq, Copy(r), Int(Wrap(exact, type), type)));
                Show(f, Copy(c), IrType.Bool);
                int low = f.Temp(IrType.U64);
                f.Assign(low, Rvalue.Cast(Copy(r), IrType.U64));
                Show(f, Copy(low), IrType.U64);
                expected += 2;
            }
            foreach (var rawX in WideValues)
            {
                var x = Wrap(rawX, type);
                f.Assign(a, Int(x, type));
                f.Assign(r, Rvalue.Unary(UnaryOp.Not, Copy(a)));
                Result(~x);
                if (type.IsSigned)
                {
                    f.Assign(r, Rvalue.Unary(UnaryOp.Neg, Copy(a)));
                    Result(-x);
                }
                foreach (var rawY in WideValues)
                {
                    var y = Wrap(rawY, type);
                    f.Assign(b, Int(y, type));
                    foreach (var (op, exact) in new[] { (BinaryOp.Add, x + y), (BinaryOp.Sub, x - y), (BinaryOp.Mul, x * y), (BinaryOp.And, x & y), (BinaryOp.Or, x | y), (BinaryOp.Xor, x ^ y) })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        Result(exact);
                    }
                    foreach (var op in new[] { BinaryOp.Eq, BinaryOp.Ne, BinaryOp.Lt, BinaryOp.Le, BinaryOp.Gt, BinaryOp.Ge })
                    {
                        f.Assign(c, Rvalue.Binary(op, Copy(a), Copy(b)));
                        Show(f, Copy(c), IrType.Bool);
                        expected++;
                    }
                }
            }
            f.Return();
            var lines = Same($"{type}", new IrModule([], [f.Build()]) { Name = "wide" });
            Check($"{type}: {expected} results were printed", lines.Length == expected, lines.Length.ToString());
            // Every "the result is the exact one" line (the first of each pair before the comparisons) is 1: none is 0 where a 1 is due.
            var g = new FunctionBuilder("main", IrType.Unit);
            int p = g.Local(type, "p", mutable: true), q = g.Local(type, "q", mutable: true), same = g.Local(IrType.Bool, "same", mutable: true);
            var big = Wrap(BigInteger.Pow(2, 100) + 12345, type);
            g.Assign(p, Int(big, type)).Assign(q, Int(ulong.MaxValue, type))
             .Assign(p, Rvalue.Binary(BinaryOp.Add, Copy(p), Copy(q)))
             .Assign(same, Rvalue.Binary(BinaryOp.Eq, Copy(p), Int(Wrap(big + ulong.MaxValue, type), type)));
            Show(g, Copy(same), IrType.Bool);
            g.Assign(p, Rvalue.Binary(BinaryOp.Mul, Copy(p), Copy(q)))
             .Assign(same, Rvalue.Binary(BinaryOp.Eq, Copy(p), Int(Wrap((big + ulong.MaxValue) * ulong.MaxValue, type), type)));
            Show(g, Copy(same), IrType.Bool);
            g.Return();
            lines = Same($"{type} exact", new IrModule([], [g.Build()]) { Name = "wideexact" });
            Check($"{type}: 2^100 + 12345 + (2^64 - 1), then × (2^64 - 1), are exact", lines.SequenceEqual(["1", "1"]), string.Join(" ", lines));
        }
    }

    /// <summary>
    /// Conversions with 128-bit integers: a narrower integer is extended by its own sign, a wide one truncated to the
    /// target (and non-zero in either half is true), i128 ↔ u128 keeps the bits.
    /// </summary>
    [Fact]
    public void Wide_integer_conversions()
    {
        var f = new FunctionBuilder("main", IrType.Unit);
        int same = f.Local(IrType.Bool, "same", mutable: true);
        int count = 0;
        foreach (var wide in new[] { IrType.I128, IrType.U128 })
        {
            foreach (var from in Integers)
            {
                int a = f.Local(from, "a", mutable: true), w = f.Local(wide, "w", mutable: true);
                foreach (var x in Edges(from))
                {
                    f.Assign(a, Int(x, from)).Assign(w, Rvalue.Cast(Copy(a), wide))
                     .Assign(same, Rvalue.Binary(BinaryOp.Eq, Copy(w), Int(Wrap(x, wide), wide)));
                    Show(f, Copy(same), IrType.Bool);
                    count++;
                }
            }
            int v = f.Local(wide, "v", mutable: true);
            var other = wide == IrType.I128 ? IrType.U128 : IrType.I128;
            int o = f.Local(other, "o", mutable: true);
            foreach (var raw in WideValues)
            {
                var x = Wrap(raw, wide);
                f.Assign(v, Int(x, wide));
                foreach (var to in Integers)
                {
                    int r = f.Temp(to);
                    f.Assign(r, Rvalue.Cast(Copy(v), to));
                    Show(f, Copy(r), to);
                    count++;
                }
                int truth = f.Temp(IrType.Bool);
                f.Assign(truth, Rvalue.Cast(Copy(v), IrType.Bool));
                Show(f, Copy(truth), IrType.Bool);
                f.Assign(o, Rvalue.Cast(Copy(v), other)).Assign(same, Rvalue.Binary(BinaryOp.Eq, Copy(o), Int(Wrap(x, other), other)));
                Show(f, Copy(same), IrType.Bool);
                count += 2;
            }
        }
        f.Return();
        var lines = Same("wide conversions", new IrModule([], [f.Build()]) { Name = "wideconv" });
        Check($"{count} results were printed", lines.Length == count, lines.Length.ToString());
    }

    /// <summary>What the back end does not compile is refused with a message that names it (never a module that fails to validate).</summary>
    [Fact]
    public void Unsupported_operations_are_refused_by_name()
    {
        string Refused(Action<FunctionBuilder> body)
        {
            var f = new FunctionBuilder("main", IrType.Unit);
            body(f);
            f.Return();
            try
            {
                WasmTests.Compile(new IrModule([], [f.Build()]) { Name = "refused" });
                return "compiled";
            }
            catch (InvalidOperationException e)
            {
                return e.Message;
            }
        }
        foreach (var op in new[] { BinaryOp.Div, BinaryOp.Rem, BinaryOp.Shl, BinaryOp.Shr })
        {
            string message = Refused(f =>
            {
                int a = f.Local(IrType.I128, "a", mutable: true);
                f.Assign(a, Int(5, IrType.I128)).Assign(a, Rvalue.Binary(op, Copy(a), Copy(a)));
            });
            Check($"i128 {op} is refused", message.Contains($"`{op}` on `i128` is not supported by the WebAssembly back end") && message.Contains("::main`"), message);
        }
        string toFloat = Refused(f =>
        {
            int a = f.Local(IrType.U128, "a", mutable: true), d = f.Local(IrType.F64, "d", mutable: true);
            f.Assign(a, Int(5, IrType.U128)).Assign(d, Rvalue.Cast(Copy(a), IrType.F64));
        });
        Check("u128 → f64 is refused", toFloat.Contains("`u128` → `f64` is not supported by the WebAssembly back end"), toFloat);
        string fromFloat = Refused(f =>
        {
            int a = f.Local(IrType.I128, "a", mutable: true), d = f.Local(IrType.F64, "d", mutable: true);
            f.Assign(d, Float(5)).Assign(a, Rvalue.Cast(Copy(d), IrType.I128));
        });
        Check("f64 → i128 is refused", fromFloat.Contains("`f64` → `i128` is not supported by the WebAssembly back end"), fromFloat);
        foreach (var type in new[] { IrType.I256, IrType.U256, IrType.F16, IrType.F128, IrType.F256 })
        {
            string message = Refused(f =>
            {
                int a = f.Local(type, "a", mutable: true);
                f.Assign(a, Rvalue.Zero(type));
            });
            Check($"{type} is refused", message.Contains($"`{type}` is not supported by the WebAssembly back end"), message);
        }
        string remainder = Refused(f =>
        {
            int a = f.Local(IrType.F64, "a", mutable: true), b = f.Local(IrType.Bool, "b", mutable: true);
            f.Assign(a, Float(5)).Assign(b, Rvalue.Binary(BinaryOp.Eq, Copy(a), Copy(a)));
        });
        Check("a supported program still compiles", remainder == "compiled", remainder);
    }
}

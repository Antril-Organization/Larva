using System.Numerics;
using Larva.IR;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The native code generators against the interpreter, operation by operation and type by type: each program prints what
/// its operations give, and the code of the x86-64 back end and of LLVM must print what the VM prints. Integers of every
/// width (the wide ones as limbs), floats from f16 to f256 (the wide ones through the runtime's soft float), and the
/// conversions between all of them.
/// </summary>
public sealed class NativeOperationTests : NativeVmTest
{
    private static readonly IrType[] Integers = [IrType.I8, IrType.I16, IrType.I32, IrType.I64, IrType.U8, IrType.U16, IrType.U32, IrType.U64];
    private static readonly IrType[] Wide = [IrType.I128, IrType.U128, IrType.I256, IrType.U256];
    private static readonly IrType[] Floats = [IrType.F16, IrType.F32, IrType.F64, IrType.F128, IrType.F256];
    private static readonly BinaryOp[] Comparisons = [BinaryOp.Eq, BinaryOp.Ne, BinaryOp.Lt, BinaryOp.Le, BinaryOp.Gt, BinaryOp.Ge];

    /// <summary>A program whose <c>main</c> calls each part in turn (small functions: the optimizer's time grows with their size).</summary>
    internal static IrModule Parts(string name, params Action<FunctionBuilder>[] parts)
    {
        var functions = new List<IrFunction>();
        for (int i = 0; i < parts.Length; i++)
        {
            var f = new FunctionBuilder($"part{i}", IrType.Unit);
            parts[i](f);
            f.Return();
            functions.Add(f.Build());
        }
        var main = new FunctionBuilder("main", IrType.Unit);
        for (int i = 0; i < parts.Length; i++)
            WasmVmTest.Invoke(main, i, [], new Place(main.Temp(IrType.Unit)));
        main.Return();
        functions.Add(main.Build());
        return new IrModule([], [.. functions]) { Name = name };
    }

    private static BigInteger[] WideValues(IrType type)
    {
        int bits = type.BitWidth!.Value;
        var max = type.IsSigned ? BigInteger.Pow(2, bits - 1) - 1 : BigInteger.Pow(2, bits) - 1;
        var min = type.IsSigned ? -BigInteger.Pow(2, bits - 1) : BigInteger.Zero;
        BigInteger[] values = [0, 1, 3, ulong.MaxValue, (BigInteger)ulong.MaxValue + 1, BigInteger.Pow(2, 100) + 12345, BigInteger.Pow(2, bits - 3) + 99, max, min, max - 1];
        return type.IsSigned ? [.. values, -1, -7, -BigInteger.Pow(2, 70) - 5, min + 1] : values;
    }

    /// <summary>
    /// Add, Sub, Mul, And, Or, Xor, the comparisons, Neg, Not, Div and Rem (truncating; MIN / -1 wraps) and the shifts (the
    /// count modulo the width; arithmetic for signed types) at the edges of every width.
    /// </summary>
    [Fact]
    public void Integer_operations_at_every_width()
    {
        var module = Parts("integers", [.. Integers.Select(type => (Action<FunctionBuilder>)(f =>
        {
            int bits = type.BitWidth!.Value;
            int a = f.Local(type, "a", mutable: true), b = f.Local(type, "b", mutable: true), r = f.Local(type, "r", mutable: true), c = f.Local(IrType.Bool, "c", mutable: true);
            var values = WasmVmTest.Edges(type).Append(7).ToArray();
            foreach (var x in values)
            {
                f.Assign(a, Int(x, type));
                f.Assign(r, Rvalue.Unary(UnaryOp.Not, Copy(a)));
                WasmVmTest.Show(f, Copy(r), type);
                if (type.IsSigned)
                {
                    f.Assign(r, Rvalue.Unary(UnaryOp.Neg, Copy(a)));
                    WasmVmTest.Show(f, Copy(r), type);
                }
                foreach (var y in values)
                {
                    f.Assign(b, Int(y, type));
                    foreach (var op in new[] { BinaryOp.Add, BinaryOp.Sub, BinaryOp.Mul, BinaryOp.And, BinaryOp.Or, BinaryOp.Xor })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        WasmVmTest.Show(f, Copy(r), type);
                    }
                    foreach (var op in Comparisons)
                    {
                        f.Assign(c, Rvalue.Binary(op, Copy(a), Copy(b)));
                        WasmVmTest.Show(f, Copy(c), IrType.Bool);
                    }
                    if (y.IsZero)
                        continue;
                    foreach (var op in new[] { BinaryOp.Div, BinaryOp.Rem })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        WasmVmTest.Show(f, Copy(r), type);
                    }
                }
                foreach (int count in new[] { 0, 1, 3, bits - 1 })
                {
                    f.Assign(b, Int(count, type));
                    foreach (var op in new[] { BinaryOp.Shl, BinaryOp.Shr })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        WasmVmTest.Show(f, Copy(r), type);
                    }
                }
            }
        }))]);
        var lines = Same("integers", module);
        Check("results were printed", lines.Length > 5000, lines.Length.ToString());
    }

    /// <summary>
    /// Conversions among the integers of up to 64 bits, bool, f32 and f64: truncation and extension by the source's sign,
    /// non-zero is true (NaN too), integers to floats (u64 unsigned, rounding to nearest) and floats to integers
    /// (saturating, NaN gives 0).
    /// </summary>
    [Fact]
    public void Conversions_among_narrow_integers_bool_and_floats()
    {
        IrType[] targets = [.. Integers, IrType.Bool, IrType.F32, IrType.F64];
        var parts = new List<Action<FunctionBuilder>>();
        foreach (var from in Integers)
        {
            parts.Add(f =>
            {
                int a = f.Local(from, "a", mutable: true);
                foreach (var x in WasmVmTest.Edges(from).Append(77))
                {
                    f.Assign(a, Int(x, from));
                    foreach (var to in targets)
                    {
                        int r = f.Temp(to);
                        f.Assign(r, Rvalue.Cast(Copy(a), to));
                        ShowAny(f, Copy(r), to);
                    }
                }
            });
        }
        double[] reals = [0.0, -0.0, 0.1, -3.75, 255.5, 1e10, -1e10, 1e30, -1e30, 1e-50, double.PositiveInfinity, double.NegativeInfinity, double.NaN];
        foreach (var from in new[] { IrType.F32, IrType.F64 })
        {
            parts.Add(f =>
            {
                int a = f.Local(from, "a", mutable: true);
                foreach (double x in reals)
                {
                    f.Assign(a, from == IrType.F32 ? Float32((float)x) : Float(x));
                    foreach (var to in targets)
                    {
                        int r = f.Temp(to);
                        f.Assign(r, Rvalue.Cast(Copy(a), to));
                        ShowAny(f, Copy(r), to);
                    }
                }
            });
        }
        parts.Add(f =>
        {
            int truth = f.Local(IrType.Bool, "t", mutable: true);
            foreach (bool value in new[] { false, true })
            {
                f.Assign(truth, Bool(value));
                foreach (var to in targets)
                {
                    int r = f.Temp(to);
                    f.Assign(r, Rvalue.Cast(Copy(truth), to));
                    ShowAny(f, Copy(r), to);
                }
                int not = f.Temp(IrType.Bool);
                f.Assign(not, Rvalue.Unary(UnaryOp.Not, Copy(truth)));
                WasmVmTest.Show(f, Copy(not), IrType.Bool);
            }
        });
        var lines = Same("conversions", Parts("conversions", [.. parts]));
        Check("results were printed", lines.Length > 900, lines.Length.ToString());
    }

    /// <summary>
    /// i128, u128, i256 and u256 (limbs): Add and Sub with the carries, Mul, And, Or, Xor, Neg and Not, the comparisons by
    /// signedness, Div and Rem (the runtime's routines) and the shifts, every limb of each result printed.
    /// </summary>
    [Fact]
    public void Wide_integer_operations()
    {
        var module = Parts("wide", [.. Wide.Select(type => (Action<FunctionBuilder>)(f =>
        {
            int bits = type.BitWidth!.Value;
            int a = f.Local(type, "a", mutable: true), b = f.Local(type, "b", mutable: true), r = f.Local(type, "r", mutable: true), c = f.Local(IrType.Bool, "c", mutable: true);
            var values = WideValues(type);
            foreach (var x in values)
            {
                f.Assign(a, Int(x, type));
                f.Assign(r, Rvalue.Unary(UnaryOp.Not, Copy(a)));
                ShowAny(f, Copy(r), type);
                if (type.IsSigned)
                {
                    f.Assign(r, Rvalue.Unary(UnaryOp.Neg, Copy(a)));
                    ShowAny(f, Copy(r), type);
                }
                foreach (var y in values)
                {
                    f.Assign(b, Int(y, type));
                    foreach (var op in new[] { BinaryOp.Add, BinaryOp.Sub, BinaryOp.Mul, BinaryOp.And, BinaryOp.Or, BinaryOp.Xor })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        ShowAny(f, Copy(r), type);
                    }
                    foreach (var op in Comparisons)
                    {
                        f.Assign(c, Rvalue.Binary(op, Copy(a), Copy(b)));
                        WasmVmTest.Show(f, Copy(c), IrType.Bool);
                    }
                    if (y.IsZero)
                        continue;
                    foreach (var op in new[] { BinaryOp.Div, BinaryOp.Rem })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        ShowAny(f, Copy(r), type);
                    }
                }
                foreach (int count in new[] { 0, 1, 63, 64, 65, 127, bits - 1 })
                {
                    f.Assign(b, Int(count, type));
                    foreach (var op in new[] { BinaryOp.Shl, BinaryOp.Shr })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        ShowAny(f, Copy(r), type);
                    }
                }
            }
        }))]);
        var lines = Same("wide integers", module);
        Check("results were printed", lines.Length > 5000, lines.Length.ToString());
    }

    /// <summary>
    /// Conversions with wide integers: a narrower integer (or a bool) extended by its own sign, a wide one truncated,
    /// 128 ↔ 256 bits (the sign filling the new limbs of a signed source), and any non-zero limb true.
    /// </summary>
    [Fact]
    public void Wide_integer_conversions()
    {
        var parts = new List<Action<FunctionBuilder>>();
        foreach (var wide in Wide)
        {
            parts.Add(f =>
            {
                foreach (var from in Integers.Append(IrType.Bool))
                {
                    int a = f.Local(from, "a", mutable: true);
                    foreach (var x in from == IrType.Bool ? [0, 1] : WasmVmTest.Edges(from))
                    {
                        int w = f.Temp(wide);
                        f.Assign(a, from == IrType.Bool ? Bool(!x.IsZero) : Int(x, from)).Assign(w, Rvalue.Cast(Copy(a), wide));
                        ShowAny(f, Copy(w), wide);
                    }
                }
                int v = f.Local(wide, "v", mutable: true);
                foreach (var x in WideValues(wide))
                {
                    f.Assign(v, Int(x, wide));
                    foreach (var to in Integers.Concat(Wide).Append(IrType.Bool))
                    {
                        int r = f.Temp(to);
                        f.Assign(r, Rvalue.Cast(Copy(v), to));
                        ShowAny(f, Copy(r), to);
                    }
                }
            });
        }
        var lines = Same("wide conversions", Parts("wideconv", [.. parts]));
        Check("results were printed", lines.Length > 1500, lines.Length.ToString());
    }

    private static readonly double[] Reals = [0.0, -0.0, 1.5, -2.25, 0.1, 3.0, 1000.0, double.PositiveInfinity, double.NegativeInfinity, double.NaN];

    /// <summary>
    /// f16, f32, f64, f128 and f256: the four operations and the remainder (fmod), the six comparisons (false with NaN but
    /// for !=) and negation, on finite values, zeros, infinities and NaN; each result compared as the f64 it converts to.
    /// </summary>
    [Fact]
    public void Float_operations_at_every_width()
    {
        var module = Parts("floats", [.. Floats.Select(type => (Action<FunctionBuilder>)(f =>
        {
            int a = f.Local(type, "a", mutable: true), b = f.Local(type, "b", mutable: true), r = f.Local(type, "r", mutable: true), c = f.Local(IrType.Bool, "c", mutable: true);
            foreach (double x in Reals)
            {
                f.Assign(a, Rvalue.Cast(Float(x), type));
                f.Assign(r, Rvalue.Unary(UnaryOp.Neg, Copy(a)));
                ShowBits(f, Copy(r));
                foreach (double y in Reals)
                {
                    f.Assign(b, Rvalue.Cast(Float(y), type));
                    foreach (var op in new[] { BinaryOp.Add, BinaryOp.Sub, BinaryOp.Mul, BinaryOp.Div, BinaryOp.Rem })
                    {
                        f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                        ShowBits(f, Copy(r));
                    }
                    foreach (var op in Comparisons)
                    {
                        f.Assign(c, Rvalue.Binary(op, Copy(a), Copy(b)));
                        WasmVmTest.Show(f, Copy(c), IrType.Bool);
                    }
                }
            }
        }))]);
        var lines = Same("floats", module);
        Check("results were printed", lines.Length == Floats.Length * Reals.Length * (1 + Reals.Length * 11), lines.Length.ToString());
    }

    /// <summary>A program converting each value (an f64 constant, converted to <paramref name="from"/> first) to each target.</summary>
    private static Action<FunctionBuilder> FloatsTo(IrType from, double[] values, IrType[] targets, List<string> labels) => f =>
    {
        int a = f.Local(from, "a", mutable: true);
        foreach (double x in values)
        {
            f.Assign(a, Rvalue.Cast(Float(x), from));
            foreach (var to in targets)
            {
                int r = f.Temp(to);
                f.Assign(r, Rvalue.Cast(Copy(a), to));
                ShowAny(f, Copy(r), to);
                Label(labels, FormattableString.Invariant($"({to})({from}){x}"), to);
            }
        }
    };

    private static readonly double[] OutOfRange = [-2.25, 65504.0, 1e10, -1e10, 1e30, -1e30, double.PositiveInfinity, double.NegativeInfinity, double.NaN];

    /// <summary>
    /// Conversions with f16, f128 and f256: to every integer of up to 64 bits (values within its range: the truncation),
    /// to bool (non-zero, NaN included), among the five floats (rounding to nearest, overflowing to infinity), and from
    /// every integer and bool.
    /// </summary>
    [Fact]
    public void Small_and_wide_float_conversions()
    {
        var parts = new List<Action<FunctionBuilder>>();
        var labels = new List<string>();
        foreach (var type in new[] { IrType.F16, IrType.F128, IrType.F256 })
        {
            parts.Add(FloatsTo(type, [0.0, -0.0, 1.5, -2.25, 77.0, 0.1, 65504.0, 1e10, -1e10, 1e30, -1e30, double.PositiveInfinity, double.NegativeInfinity, double.NaN], [.. Floats, IrType.Bool], labels));
            parts.Add(FloatsTo(type, [0.0, -0.0, 1.5, -2.25, 77.0, 0.1, -100.5, 127.0, -128.0], [.. Integers.Where(t => t.IsSigned)], labels));
            parts.Add(FloatsTo(type, [0.0, -0.0, 1.5, 77.0, 0.1, 200.75, 255.0], [.. Integers.Where(t => !t.IsSigned)], labels));
            parts.Add(f =>
            {
                foreach (var from in Integers.Append(IrType.Bool))
                {
                    int a = f.Local(from, "a", mutable: true);
                    foreach (var x in from == IrType.Bool ? [0, 1] : WasmVmTest.Edges(from).Append(77))
                    {
                        int r = f.Temp(type);
                        f.Assign(a, from == IrType.Bool ? Bool(!x.IsZero) : Int(x, from)).Assign(r, Rvalue.Cast(Copy(a), type));
                        ShowAny(f, Copy(r), type);
                        Label(labels, $"({type})({from}){x}", type);
                    }
                }
            });
        }
        var lines = Same("float conversions", Parts("floatconv", [.. parts]), labels: labels);
        Check("results were printed", lines.Length == labels.Count && lines.Length > 600, lines.Length.ToString());
    }

    /// <summary>
    /// Larva's rule for every back end (see <see cref="X64Tests.Float_to_integer_conversions_saturate"/>): a float out of
    /// the integer's range gives the nearest limit and NaN gives 0. An f128 or an f256 follows it too, as in the VM.
    /// </summary>
    [Fact]
    public void Wide_floats_out_of_an_integers_range_saturate()
    {
        var labels = new List<string>();
        var module = Parts("widesat", FloatsTo(IrType.F128, OutOfRange, Integers, labels), FloatsTo(IrType.F256, OutOfRange, Integers, labels));
        Same("f128 and f256 to integers", module, labels: labels);
    }

    /// <summary>The same rule for an f16: 65504 (the largest half) is past an i8 and an i16, an infinity past everything, a negative below every unsigned type.</summary>
    [Fact]
    public void Halves_out_of_an_integers_range_saturate()
    {
        var labels = new List<string>();
        Same("f16 to integers", Parts("halfsat", FloatsTo(IrType.F16, OutOfRange, Integers, labels)), labels: labels);
    }

    /// <summary>
    /// Wide integers and floats: i128, u128, i256 and u256 to every float (rounding to nearest) and every float to them
    /// (truncating, values within their range).
    /// </summary>
    [Fact]
    public void Wide_integers_and_floats_convert()
    {
        var parts = new List<Action<FunctionBuilder>>();
        var labels = new List<string>();
        foreach (var wide in Wide)
        {
            parts.Add(f =>
            {
                int v = f.Local(wide, "v", mutable: true);
                foreach (var x in WideValues(wide))
                {
                    f.Assign(v, Int(x, wide));
                    foreach (var to in Floats)
                    {
                        int r = f.Temp(to);
                        f.Assign(r, Rvalue.Cast(Copy(v), to));
                        ShowAny(f, Copy(r), to);
                        Label(labels, $"({to})({wide}){x}", to);
                    }
                }
            });
            foreach (var from in Floats)
                parts.Add(FloatsTo(from, wide.IsSigned ? [0.0, -0.0, 1.5, -2.25, 77.0, 1000.0, -1000.0] : [0.0, -0.0, 1.5, 77.0, 1000.0], [wide], labels));
            foreach (var from in Floats.Where(t => t != IrType.F16))
                parts.Add(FloatsTo(from, wide.IsSigned ? [1e10, -1e10, 1e30, -1e30] : [1e10, 1e30], [wide], labels));
        }
        var lines = Same("wide integers and floats", Parts("widefloat", [.. parts]), labels: labels, llvm: false);
        Check("results were printed", lines.Length == labels.Count, lines.Length.ToString());
    }

    /// <summary>The same conversions from LLVM's code: no routine of a C runtime may be needed (none is linked, and the JIT has none).</summary>
    [Fact]
    public void Wide_integers_and_floats_convert_from_llvms_code()
    {
        var labels = new List<string>();
        var parts = new List<Action<FunctionBuilder>>();
        foreach (var wide in Wide)
        {
            foreach (var from in Floats)
                parts.Add(FloatsTo(from, [0.0, 1.5, 77.0, 1000.0], [wide], labels));
        }
        Same("wide integers and floats", Parts("widefloat", [.. parts]), labels: labels);
    }

    /// <summary>A shift's count may be of another integer type than the value: it is converted to the value's, then taken modulo its width.</summary>
    [Fact]
    public void Shift_counts_of_another_type()
    {
        var labels = new List<string>();
        var module = Parts("counts", f =>
        {
            foreach (var type in new[] { IrType.I8, IrType.U16, IrType.I32, IrType.I64, IrType.U64, IrType.I128, IrType.U256 })
            {
                int a = f.Local(type, "a", mutable: true), r = f.Local(type, "r", mutable: true);
                f.Assign(a, Int(type.IsSigned ? -77 : 77, type));
                foreach (var count in new[] { IrType.U8, IrType.I16, IrType.I64, IrType.U64, IrType.I128 }.Where(c => c != type))
                {
                    foreach (int by in new[] { 0, 3, 7 })
                    {
                        int n = f.Local(count, "n", mutable: true);
                        f.Assign(n, Int(by, count));
                        foreach (var op in new[] { BinaryOp.Shl, BinaryOp.Shr })
                        {
                            f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(n)));
                            ShowAny(f, Copy(r), type);
                            Label(labels, $"({type}){(type.IsSigned ? -77 : 77)} {op} ({count}){by}", type);
                            f.Assign(r, Rvalue.Binary(op, Copy(a), Int(by, count)));
                            ShowAny(f, Copy(r), type);
                            Label(labels, $"({type}){(type.IsSigned ? -77 : 77)} {op} constant ({count}){by}", type);
                        }
                    }
                }
            }
        });
        var lines = Same("shift counts", module, labels: labels);
        Check("results were printed", lines.Length == labels.Count, lines.Length.ToString());
    }

    /// <summary>
    /// Sums the soft float aligns by hand: magnitudes so far apart that the smaller one is only a sticky bit, opposite
    /// values that cancel to +0, and results that overflow to infinity or round into the subnormals; on f128 and f256.
    /// </summary>
    [Fact]
    public void Wide_float_sums_of_far_apart_magnitudes()
    {
        var labels = new List<string>();
        (double, double)[] pairs = [(1e300, 1e-300), (-1e300, 1e-300), (1e-300, 1e300), (1.5, -1.5), (-1.5, 1.5), (1e300, 1e300), (3.0, 1e-200), (double.MaxValue, double.MaxValue), (double.Epsilon, -double.Epsilon), (0.0, -0.0), (-0.0, -0.0)];
        var module = Parts("farapart", [.. new[] { IrType.F128, IrType.F256 }.Select(type => (Action<FunctionBuilder>)(f =>
        {
            int a = f.Local(type, "a", mutable: true), b = f.Local(type, "b", mutable: true), r = f.Local(type, "r", mutable: true), big = f.Local(type, "big", mutable: true), c = f.Local(IrType.Bool, "c", mutable: true);
            foreach (var (x, y) in pairs)
            {
                f.Assign(a, Rvalue.Cast(Float(x), type)).Assign(b, Rvalue.Cast(Float(y), type));
                foreach (var op in new[] { BinaryOp.Add, BinaryOp.Sub, BinaryOp.Mul, BinaryOp.Div })
                {
                    f.Assign(r, Rvalue.Binary(op, Copy(a), Copy(b)));
                    ShowBits(f, Copy(r));
                    labels.Add(FormattableString.Invariant($"({type}) {x} {op} {y}"));
                    // Is the sum still the larger operand (the smaller one lost), or just past it?
                    f.Assign(c, Rvalue.Binary(BinaryOp.Eq, Copy(r), Copy(a)));
                    WasmVmTest.Show(f, Copy(c), IrType.Bool);
                    labels.Add(FormattableString.Invariant($"({type}) {x} {op} {y} == {x}"));
                    f.Assign(c, Rvalue.Binary(BinaryOp.Gt, Copy(r), Copy(a)));
                    WasmVmTest.Show(f, Copy(c), IrType.Bool);
                    labels.Add(FormattableString.Invariant($"({type}) {x} {op} {y} > {x}"));
                }
            }
            // Past the format's range: 1e300 squared again and again overflows an f128 (not an f256 as soon), and its inverse underflows.
            f.Assign(big, Rvalue.Cast(Float(1e300), type)).Assign(a, Rvalue.Cast(Float(1.0), type));
            for (int i = 0; i < 6; i++)
            {
                f.Assign(big, Rvalue.Binary(BinaryOp.Mul, Copy(big), Copy(big))).Assign(r, Rvalue.Binary(BinaryOp.Div, Copy(a), Copy(big)));
                ShowBits(f, Copy(big));
                labels.Add($"({type}) 1e300 squared {i + 1} times");
                ShowBits(f, Copy(r));
                labels.Add($"({type}) its inverse");
                f.Assign(c, Rvalue.Binary(BinaryOp.Gt, Copy(r), Rvalue_Zero(f, type)));
                WasmVmTest.Show(f, Copy(c), IrType.Bool);
                labels.Add($"({type}) the inverse is above zero");
            }
        }))]);
        var lines = Same("far apart", module, labels: labels);
        Check("results were printed", lines.Length == labels.Count, lines.Length.ToString());
    }

    /// <summary>A zero of <paramref name="type"/> in a fresh local.</summary>
    private static Operand Rvalue_Zero(FunctionBuilder f, IrType type)
    {
        int zero = f.Temp(type);
        f.Assign(zero, Rvalue.Cast(Float(0.0), type));
        return Copy(zero);
    }
}

using System.Globalization;
using System.Numerics;
using Larva.Hir.Lowering; // SoftFloat.cs is compiled into this assembly too (and into the language packs)

namespace Larva.Tests;

/// <summary>
/// The software floating point, operation by operation: on f64, f32 and f16 every result is the bit pattern the hardware
/// (.NET's <see cref="double"/>, <see cref="float"/> and <see cref="Half"/>) gives; on f128 and f256 known constants.
/// </summary>
public sealed class SoftFloatArithmeticTests : CheckedTest
{
    private static readonly FloatFormat F64 = FloatFormat.Double, F32 = FloatFormat.Single, F16 = FloatFormat.Half, F128 = FloatFormat.Quad;

    private static BigInteger D(double value) => BitConverter.DoubleToUInt64Bits(value);
    private static BigInteger S(float value) => BitConverter.SingleToUInt32Bits(value);
    private static BigInteger H(Half value) => BitConverter.HalfToUInt16Bits(value);
    private static BigInteger Hex(string digits) => BigInteger.Parse("0" + digits, NumberStyles.HexNumber);

    /// <summary>The bits the hardware gives, with its NaNs made the canonical one (positive, quiet).</summary>
    private static BigInteger Canon(double value) => double.IsNaN(value) ? F64.NaN : D(value);
    private static BigInteger Canon(float value) => float.IsNaN(value) ? F32.NaN : S(value);
    private static BigInteger Canon(Half value) => Half.IsNaN(value) ? F16.NaN : H(value);

    private static readonly double[] Doubles =
    [
        0.0, -0.0, 1.0, -1.0, 1.5, -1.5, 1.25, 0.1, -0.1, 0.5, -0.5, 2.5, 3.5, -2.5, 3.0, 7.0, 10.0, 1e16, -1e16, 1e-16, 123456.789, -98765.4321,
        9007199254740993.0, 4503599627370496.5, double.MaxValue, -double.MaxValue, 1e308, double.Epsilon, -double.Epsilon,
        2.2250738585072014e-308, 2.225073858507201e-308, 1e-310, -3e-320, 0.49999999999999994, 1.0000000000000002,
        double.PositiveInfinity, double.NegativeInfinity, double.NaN,
    ];

    private static readonly float[] Singles =
    [
        0f, -0f, 1f, -1f, 1.5f, 0.1f, -0.1f, 3f, 16777217f, 1e-40f, -1e-45f, float.MaxValue, -float.MaxValue, float.Epsilon, 1.17549435e-38f,
        2.5f, -3.5f, 1e20f, 1e-20f, float.PositiveInfinity, float.NegativeInfinity, float.NaN,
    ];

    // ── The formats ────────────────────────────────────────────────

    [Fact]
    public void Formats_have_the_ieee_field_widths_and_special_values()
    {
        Check("f16 is 1 + 5 + 10 bits, bias 15", F16.Bits == 16 && F16.Bias == 15 && F16.MinExponent == -14 && F16.MaxExponent == 15);
        Check("f32 is 1 + 8 + 23 bits, bias 127", F32.Bits == 32 && F32.Bias == 127 && F32.ExponentMask == 0xFF);
        Check("f64 is 1 + 11 + 52 bits, bias 1023", F64.Bits == 64 && F64.Bias == 1023 && F64.MinExponent == -1022);
        Check("f128 is 1 + 15 + 112 bits, bias 16383", F128.Bits == 128 && F128.Bias == 16383);
        Check("f256 is 1 + 19 + 236 bits, bias 262143", FloatFormat.Octuple.Bits == 256 && FloatFormat.Octuple.Bias == 262143);
        Check("f64's sign bit, fraction mask and mask", F64.SignBit == D(-0.0) && F64.FractionMask == 0xFFFFFFFFFFFFF && F64.Mask == ulong.MaxValue);
        Check("f64's infinities, zeros and NaN", F64.Infinity(false) == D(double.PositiveInfinity) && F64.Infinity(true) == D(double.NegativeInfinity)
            && F64.Zero(false).IsZero && F64.Zero(true) == D(-0.0) && F64.NaN == 0x7FF8000000000000);
        Check("f16's NaN is 0x7E00", F16.NaN == 0x7E00);
        foreach (var (bits, format) in new[] { (16, F16), (32, F32), (64, F64), (128, F128), (256, FloatFormat.Octuple) })
            Check($"the {bits}-bit format", FloatFormat.Of(bits) == format);
        var e = Assert.Throws<ArgumentException>(() => FloatFormat.Of(80));
        Assert.Equal("there is no 80-bit float format", e.Message);
    }

    // ── Arithmetic against the hardware ────────────────────────────

    [Fact]
    public void Double_arithmetic_matches_the_hardware_bit_for_bit()
    {
        int wrong = 0;
        string first = "";
        void Same(string what, BigInteger actual, double expected)
        {
            if (actual != Canon(expected) && wrong++ == 0)
                first = $"{what}: {actual:x} instead of {Canon(expected):x}";
        }
        foreach (double a in Doubles)
        {
            foreach (double b in Doubles)
            {
                Same($"{a:R} + {b:R}", SoftFloat.Add(D(a), D(b), F64), a + b);
                Same($"{a:R} - {b:R}", SoftFloat.Sub(D(a), D(b), F64), a - b);
                Same($"{a:R} * {b:R}", SoftFloat.Mul(D(a), D(b), F64), a * b);
                Same($"{a:R} / {b:R}", SoftFloat.Div(D(a), D(b), F64), a / b);
                Same($"{a:R} % {b:R}", SoftFloat.Rem(D(a), D(b), F64), a % b);
            }
            Same($"sqrt {a:R}", SoftFloat.Sqrt(D(a), F64), Math.Sqrt(a));
            Same($"floor {a:R}", SoftFloat.RoundToInteger(D(a), SoftFloat.Rounding.Floor, F64), Math.Floor(a));
            Same($"ceil {a:R}", SoftFloat.RoundToInteger(D(a), SoftFloat.Rounding.Ceiling, F64), Math.Ceiling(a));
            Same($"trunc {a:R}", SoftFloat.RoundToInteger(D(a), SoftFloat.Rounding.Truncate, F64), Math.Truncate(a));
            Same($"round {a:R}", SoftFloat.RoundToInteger(D(a), SoftFloat.Rounding.Nearest, F64), Math.Round(a, MidpointRounding.ToEven));
        }
        Check($"{Doubles.Length}² pairs of f64: + - * / % and sqrt, floor, ceil, trunc, round", wrong == 0, $"{wrong} wrong; first: {first}");
    }

    [Fact]
    public void Single_and_half_arithmetic_match_the_hardware_bit_for_bit()
    {
        int wrong = 0;
        string first = "";
        void Same(string what, BigInteger actual, BigInteger expected)
        {
            if (actual != expected && wrong++ == 0)
                first = $"{what}: {actual:x} instead of {expected:x}";
        }
        foreach (float a in Singles)
        {
            foreach (float b in Singles)
            {
                Same($"f32 {a:R} + {b:R}", SoftFloat.Add(S(a), S(b), F32), Canon(a + b));
                Same($"f32 {a:R} - {b:R}", SoftFloat.Sub(S(a), S(b), F32), Canon(a - b));
                Same($"f32 {a:R} * {b:R}", SoftFloat.Mul(S(a), S(b), F32), Canon(a * b));
                Same($"f32 {a:R} / {b:R}", SoftFloat.Div(S(a), S(b), F32), Canon(a / b));
                Same($"f32 {a:R} % {b:R}", SoftFloat.Rem(S(a), S(b), F32), Canon(a % b));
            }
            Same($"f32 sqrt {a:R}", SoftFloat.Sqrt(S(a), F32), Canon(MathF.Sqrt(a)));
        }
        Check("f32: + - * / % and sqrt", wrong == 0, $"{wrong} wrong; first: {first}");

        wrong = 0;
        var halves = new[] { 0.0, -0.0, 1.0, -1.5, 0.1, 3.0, 65504.0, -65504.0, 5.9604645e-8, 6.1035156e-5, 1e-6, 2049.0, double.PositiveInfinity, double.NaN }
            .Select(d => (Half)d).ToArray();
        // (Half's own operators go through f32, which rounds twice: the exact result is taken from f64.)
        foreach (Half a in halves)
        {
            foreach (Half b in halves)
            {
                Same($"f16 {a} + {b}", SoftFloat.Add(H(a), H(b), F16), Canon((Half)((double)a + (double)b)));
                Same($"f16 {a} - {b}", SoftFloat.Sub(H(a), H(b), F16), Canon((Half)((double)a - (double)b)));
                Same($"f16 {a} * {b}", SoftFloat.Mul(H(a), H(b), F16), Canon((Half)((double)a * (double)b)));
                Same($"f16 {a} / {b}", SoftFloat.Div(H(a), H(b), F16), Canon((Half)((double)a / (double)b)));
            }
            Same($"f16 sqrt {a}", SoftFloat.Sqrt(H(a), F16), Canon((Half)Math.Sqrt((double)a)));
        }
        Check("f16: + - * / and sqrt", wrong == 0, $"{wrong} wrong; first: {first}");
    }

    [Fact]
    public void Special_values_follow_ieee_754()
    {
        BigInteger inf = F64.Infinity(false), ninf = F64.Infinity(true), nan = F64.NaN, zero = F64.Zero(false), nzero = F64.Zero(true), one = D(1), signalling = 0x7FF0000000000001;
        Check("inf - inf is NaN", SoftFloat.Sub(inf, inf, F64) == nan && SoftFloat.Add(inf, ninf, F64) == nan);
        Check("inf + inf is inf, -inf + 1 is -inf, 1 + -inf is -inf", SoftFloat.Add(inf, inf, F64) == inf && SoftFloat.Add(ninf, one, F64) == ninf && SoftFloat.Add(one, ninf, F64) == ninf);
        Check("x - x is +0; -0 + -0 is -0; -0 + +0 is +0", SoftFloat.Sub(one, one, F64) == zero && SoftFloat.Add(nzero, nzero, F64) == nzero && SoftFloat.Add(nzero, zero, F64) == zero);
        Check("0 + x and x + 0 are x", SoftFloat.Add(zero, D(-2.5), F64) == D(-2.5) && SoftFloat.Add(D(-2.5), nzero, F64) == D(-2.5));
        Check("0 * inf is NaN; -2 * inf is -inf; -0 * 3 is -0", SoftFloat.Mul(zero, inf, F64) == nan && SoftFloat.Mul(D(-2), inf, F64) == ninf && SoftFloat.Mul(nzero, D(3), F64) == nzero);
        Check("inf / inf and 0 / 0 are NaN", SoftFloat.Div(inf, ninf, F64) == nan && SoftFloat.Div(zero, nzero, F64) == nan);
        Check("1 / 0 is inf, -1 / 0 is -inf, 1 / -inf is -0, inf / -2 is -inf", SoftFloat.Div(one, zero, F64) == inf && SoftFloat.Div(D(-1), zero, F64) == ninf
            && SoftFloat.Div(one, ninf, F64) == nzero && SoftFloat.Div(inf, D(-2), F64) == ninf);
        Check("inf % 2, 2 % 0 are NaN; 2 % inf is 2; -0 % 2 is -0; -6 % 3 is -0", SoftFloat.Rem(inf, D(2), F64) == nan && SoftFloat.Rem(D(2), zero, F64) == nan
            && SoftFloat.Rem(D(2), inf, F64) == D(2) && SoftFloat.Rem(nzero, D(2), F64) == nzero && SoftFloat.Rem(D(-6), D(3), F64) == nzero);
        Check("sqrt(-1) and sqrt(-inf) are NaN; sqrt(-0) is -0; sqrt(inf) is inf", SoftFloat.Sqrt(D(-1), F64) == nan && SoftFloat.Sqrt(ninf, F64) == nan
            && SoftFloat.Sqrt(nzero, F64) == nzero && SoftFloat.Sqrt(inf, F64) == inf);
        Check("a NaN operand gives the canonical NaN, whatever its payload or sign", new[] { SoftFloat.Add(signalling, one, F64), SoftFloat.Sub(one, signalling, F64),
            SoftFloat.Mul(signalling | F64.SignBit, one, F64), SoftFloat.Div(one, signalling, F64), SoftFloat.Rem(signalling, one, F64), SoftFloat.Sqrt(signalling, F64),
            SoftFloat.Min(signalling, one, F64), SoftFloat.Max(one, signalling, F64), SoftFloat.RoundToInteger(signalling, SoftFloat.Rounding.Floor, F64) }.All(r => r == nan));
        Check("overflow goes to the infinity of the sign", SoftFloat.Mul(D(1e200), D(-1e200), F64) == ninf && SoftFloat.Add(D(double.MaxValue), D(double.MaxValue), F64) == inf);
        Check("underflow is gradual, then a zero of the sign", SoftFloat.Div(D(double.Epsilon), D(-2), F64) == nzero && SoftFloat.Mul(D(1e-200), D(1e-200), F64) == zero
            && SoftFloat.Div(D(2.2250738585072014e-308), D(4), F64) == D(5.562684646268003e-309));
        Check("classification", SoftFloat.IsNaN(nan, F64) && SoftFloat.IsNaN(signalling, F64) && !SoftFloat.IsNaN(inf, F64) && SoftFloat.IsInfinity(ninf, F64)
            && !SoftFloat.IsInfinity(one, F64) && SoftFloat.IsNegative(nzero, F64) && !SoftFloat.IsNegative(one, F64));
        Check("neg flips the sign only (of NaN and zero too)", SoftFloat.Neg(one, F64) == D(-1) && SoftFloat.Neg(nzero, F64) == zero && SoftFloat.Neg(nan, F64) == (nan | F64.SignBit));
        Check("abs clears it", SoftFloat.Abs(D(-1.5), F64) == D(1.5) && SoftFloat.Abs(nzero, F64) == zero && SoftFloat.Abs(ninf, F64) == inf);
        Check("bits above the format are ignored", SoftFloat.Add(one | BigInteger.One << 64, one, F64) == D(2) && SoftFloat.Neg(one | BigInteger.One << 70, F64) == D(-1)
            && SoftFloat.Abs(D(-1) | BigInteger.One << 64, F64) == one);
    }

    [Fact]
    public void Rounding_to_an_integer_goes_the_way_asked()
    {
        BigInteger Round(double x, SoftFloat.Rounding mode) => SoftFloat.RoundToInteger(D(x), mode, F64);
        Check("floor(-0.5) = -1, floor(0.5) = +0, floor(-2) = -2", Round(-0.5, SoftFloat.Rounding.Floor) == D(-1) && Round(0.5, SoftFloat.Rounding.Floor) == D(0.0) && Round(-2, SoftFloat.Rounding.Floor) == D(-2));
        Check("ceil(-0.5) = -0, ceil(0.5) = 1, ceil(1e-320) = 1", Round(-0.5, SoftFloat.Rounding.Ceiling) == D(-0.0) && Round(0.5, SoftFloat.Rounding.Ceiling) == D(1) && Round(1e-320, SoftFloat.Rounding.Ceiling) == D(1));
        Check("trunc(-1.9) = -1, trunc(-0.9) = -0", Round(-1.9, SoftFloat.Rounding.Truncate) == D(-1) && Round(-0.9, SoftFloat.Rounding.Truncate) == D(-0.0));
        Check("ties go to even: 0.5 → 0, 1.5 → 2, 2.5 → 2, -3.5 → -4", Round(0.5, SoftFloat.Rounding.Nearest) == D(0.0) && Round(1.5, SoftFloat.Rounding.Nearest) == D(2)
            && Round(2.5, SoftFloat.Rounding.Nearest) == D(2) && Round(-3.5, SoftFloat.Rounding.Nearest) == D(-4));
        Check("past a tie the nearer one: 2.5000000000000004 → 3, 0.49999999999999994 → 0", Round(2.5000000000000004, SoftFloat.Rounding.Nearest) == D(3) && Round(0.49999999999999994, SoftFloat.Rounding.Nearest) == D(0.0));
        Check("integers, infinities and zeros stay", Round(1e300, SoftFloat.Rounding.Floor) == D(1e300) && Round(double.NegativeInfinity, SoftFloat.Rounding.Ceiling) == D(double.NegativeInfinity)
            && Round(-0.0, SoftFloat.Rounding.Nearest) == D(-0.0) && Round(4503599627370497.0, SoftFloat.Rounding.Nearest) == D(4503599627370497.0));
    }

    // ── Comparison ─────────────────────────────────────────────────

    [Fact]
    public void Comparison_orders_like_the_hardware_and_nan_is_unordered()
    {
        int wrong = 0;
        string first = "";
        foreach (double a in Doubles)
        {
            foreach (double b in Doubles)
            {
                int? expected = double.IsNaN(a) || double.IsNaN(b) ? null : a < b ? -1 : a > b ? 1 : 0;
                int? actual = SoftFloat.Compare(D(a), D(b), F64);
                if (actual != expected && wrong++ == 0)
                    first = $"compare({a:R}, {b:R}) = {actual?.ToString() ?? "unordered"}";
                var min = SoftFloat.Min(D(a), D(b), F64);
                var max = SoftFloat.Max(D(a), D(b), F64);
                // The first operand on a tie (+0 and -0 are equal), the canonical NaN when unordered.
                var wantMin = expected is null ? F64.NaN : expected <= 0 ? D(a) : D(b);
                var wantMax = expected is null ? F64.NaN : expected >= 0 ? D(a) : D(b);
                if ((min != wantMin || max != wantMax) && wrong++ == 0)
                    first = $"min/max({a:R}, {b:R}) = {min:x}, {max:x}";
            }
        }
        Check("compare, min and max over every pair of f64", wrong == 0, $"{wrong} wrong; first: {first}");
        Check("+0 equals -0", SoftFloat.Compare(D(0.0), D(-0.0), F64) == 0);
        Check("a subnormal against a normal of the same leading exponent", SoftFloat.Compare(D(2.225073858507201e-308), D(2.2250738585072014e-308), F64) == -1);
        Check("f16 against f16: 1.5 > 1.25, -1.5 < -1.25", SoftFloat.Compare(H((Half)1.5), H((Half)1.25), F16) == 1 && SoftFloat.Compare(H((Half)(-1.5)), H((Half)(-1.25)), F16) == -1);
    }

    // ── Conversions ────────────────────────────────────────────────

    [Fact]
    public void Conversions_between_formats_round_once_and_keep_the_specials()
    {
        int wrong = 0;
        string first = "";
        foreach (double d in Doubles)
        {
            if (SoftFloat.Convert(D(d), F64, F32) != Canon((float)d) && wrong++ == 0)
                first = $"f64 {d:R} → f32";
            if (SoftFloat.Convert(D(d), F64, F16) != Canon((Half)d) && wrong++ == 0)
                first = $"f64 {d:R} → f16";
            // Widening is exact: there and back gives the same bits.
            foreach (var wide in new[] { F128, FloatFormat.Octuple })
            {
                if (SoftFloat.Convert(SoftFloat.Convert(D(d), F64, wide), wide, F64) != Canon(d) && wrong++ == 0)
                    first = $"f64 {d:R} → f{wide.Bits} → f64";
            }
            if (SoftFloat.FromDouble(d, F64) != Canon(d) || !SoftFloat.ToDouble(D(d), F64).Equals(double.IsNaN(d) ? BitConverter.UInt64BitsToDouble(0x7FF8000000000000) : d))
            {
                if (wrong++ == 0)
                    first = $"FromDouble / ToDouble {d:R}";
            }
        }
        foreach (float s in Singles)
        {
            if (SoftFloat.Convert(S(s), F32, F64) != Canon((double)s) && wrong++ == 0)
                first = $"f32 {s:R} → f64";
            if (SoftFloat.FromDouble(s, F32) != Canon(s) && wrong++ == 0)
                first = $"FromDouble({s:R}, f32)";
        }
        Check("f64 ↔ f32, f16, f128, f256", wrong == 0, $"{wrong} wrong; first: {first}");
        Check("1.0 as f128 and f256", SoftFloat.FromDouble(1.0, F128) == Hex("3FFF") << 112 && SoftFloat.FromDouble(1.0, FloatFormat.Octuple) == Hex("3FFFF") << 236);
        Check("-2.5 as f128", SoftFloat.FromDouble(-2.5, F128) == Hex("C0004") << 108);
        Check("f128 back to a double rounds: 1/3", SoftFloat.ToDouble(Hex("3FFD5555555555555555555555555555"), F128) == 1.0 / 3.0);
        Check("an f128 too big for f64 is an infinity, too small a zero", double.IsNegativeInfinity(SoftFloat.ToDouble(Hex("C3FF") << 112 | Hex("8") << 108, F128))
            && SoftFloat.ToDouble(Hex("0001") << 112, F128) == 0.0);
    }

    [Fact]
    public void Integers_convert_exactly_or_round_to_nearest_even()
    {
        int wrong = 0;
        string first = "";
        foreach (long value in new[] { 0L, 1, -1, 42, -1000, 1L << 53, (1L << 53) + 1, (1L << 53) + 3, long.MaxValue, long.MinValue, 123456789012345678 })
        {
            if (SoftFloat.FromInteger(value, F64) != D(value) && wrong++ == 0)
                first = $"{value} → f64";
            if (SoftFloat.FromInteger(value, F32) != S(value) && wrong++ == 0)
                first = $"{value} → f32";
        }
        Check("i64 → f64 and f32 as the hardware converts", wrong == 0, $"{wrong} wrong; first: {first}");
        Check("0 is +0", SoftFloat.FromInteger(0, F64).IsZero);
        Check("2^100 + 1 is exact in f128", SoftFloat.FromInteger(BigInteger.Pow(2, 100) + 1, F128) == (Hex("4063") << 112 | BigInteger.One << 12));
        Check("65520 overflows f16 (ties to even reach 2^16)", SoftFloat.FromInteger(65520, F16) == F16.Infinity(false) && SoftFloat.FromInteger(-65519, F16) == H((Half)(-65504.0)));

        Check("toward zero: 2.9 → 2, -2.9 → -2, 0.9 → 0", SoftFloat.ToInteger(D(2.9), F64) == 2 && SoftFloat.ToInteger(D(-2.9), F64) == -2 && SoftFloat.ToInteger(D(0.9), F64).IsZero);
        Check("1e30 keeps every digit a double holds", SoftFloat.ToInteger(D(1e30), F64) == new BigInteger(1e30));
        Check("NaN and the infinities are 0", SoftFloat.ToInteger(F64.NaN, F64).IsZero && SoftFloat.ToInteger(F64.Infinity(true), F64).IsZero && SoftFloat.ToInteger(D(-0.0), F64).IsZero);
        Check("f128 2^100 + 1 comes back whole", SoftFloat.ToInteger(SoftFloat.FromInteger(BigInteger.Pow(2, 100) + 1, F128), F128) == BigInteger.Pow(2, 100) + 1);
    }

    [Fact]
    public void Decimal_text_is_correctly_rounded()
    {
        int wrong = 0;
        string first = "";
        foreach (string text in new[]
        {
            "0", "-0", "1", "+1", "-1.5", "0.1", "3.14159", "1e10", "1E-10", "1.5e+3", "123_456.7_8", "2.2250738585072014e-308", "4.9e-324", "2.47e-324", "2.48e-324",
            "1.7976931348623157e308", "1.7976931348623159e308", "9007199254740993", "9007199254740993.0000001", "0.000", "100000000000000000000000",
            "8.5", "0.30000000000000004", "5e-1", ".5", "5.",
        })
        {
            double expected = double.Parse(text.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture);
            if (SoftFloat.FromText(text, F64) != D(expected) && wrong++ == 0)
                first = $"`{text}` as f64: {SoftFloat.FromText(text, F64):x} instead of {D(expected):x}";
            float single = float.Parse(text.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture);
            if (SoftFloat.FromText(text, F32) != S(single) && wrong++ == 0)
                first = $"`{text}` as f32: {SoftFloat.FromText(text, F32):x} instead of {S(single):x}";
        }
        Check("literals read as the hardware's parser reads them (f64 and f32)", wrong == 0, $"{wrong} wrong; first: {first}");
        Check("0.1 as f128", SoftFloat.FromText("0.1", F128) == Hex("3FFB999999999999999999999999999A"));
        Check("pi as f128", SoftFloat.FromText("3.14159265358979323846264338327950288", F128) == Hex("4000921FB54442D18469898CC51701B8"));
        Check("-0 keeps its sign; digits × 10^exponent", SoftFloat.FromText("-0.0", F64) == D(-0.0) && SoftFloat.FromDecimal(true, 25, -1, F64) == D(-2.5)
            && SoftFloat.FromDecimal(false, 0, 5, F64).IsZero && SoftFloat.FromDecimal(false, 3, 2, F64) == D(300));
        Assert.Throws<FormatException>(() => SoftFloat.FromText("abc", F64));
    }

    // ── The wide formats ───────────────────────────────────────────

    [Fact]
    public void Quad_and_octuple_results_are_correctly_rounded()
    {
        BigInteger one = Hex("3FFF") << 112, two = Hex("4000") << 112, three = SoftFloat.FromInteger(3, F128);
        var third = Hex("3FFD5555555555555555555555555555");
        Check("f128: 1 / 3", SoftFloat.Div(one, three, F128) == third);
        Check("f128: sqrt 2", SoftFloat.Sqrt(two, F128) == Hex("3FFF6A09E667F3BCC908B2FB1366EA95"));
        Check("f128: sqrt 4 = 2 (exact, an odd exponent halved)", SoftFloat.Sqrt(SoftFloat.FromInteger(4, F128), F128) == two && SoftFloat.Sqrt(SoftFloat.FromInteger(9, F128), F128) == three);
        Check("f128: 1/3 + 1/3 = 2/3 (the exponent up by one)", SoftFloat.Add(third, third, F128) == third + (BigInteger.One << 112));
        Check("f128: 1/3 * 3 rounds back to 1", SoftFloat.Mul(third, three, F128) == one);
        Check("f128: 1 + 2^-112 is the next number, 1 + 2^-113 ties back to 1", SoftFloat.Add(one, Hex("3F8F") << 112, F128) == one + 1 && SoftFloat.Add(one, Hex("3F8E") << 112, F128) == one);
        Check("f128: (1 + 2^-112) - 1 = 2^-112", SoftFloat.Sub(one + 1, one, F128) == Hex("3F8F") << 112);
        Check("f128: 7 % 3 = 1, -7.5 % 2 = -1.5", SoftFloat.Rem(SoftFloat.FromInteger(7, F128), three, F128) == one
            && SoftFloat.Rem(SoftFloat.FromDouble(-7.5, F128), two, F128) == SoftFloat.FromDouble(-1.5, F128));
        Check("f128: the smallest subnormal halves to zero, doubles exactly", SoftFloat.Div(BigInteger.One, two, F128).IsZero && SoftFloat.Add(BigInteger.One, BigInteger.One, F128) == 2);
        Check("f128: the largest number plus itself is infinity", SoftFloat.Add(F128.Infinity(false) - 1, F128.Infinity(false) - 1, F128) == F128.Infinity(false));
        var f256 = FloatFormat.Octuple;
        BigInteger wideOne = SoftFloat.FromInteger(1, f256), wideThree = SoftFloat.FromInteger(3, f256);
        var wideThird = SoftFloat.Div(wideOne, wideThree, f256);
        Check("f256: 1 / 3 is 0x3FFFD then 0101… in 236 bits", wideThird == (Hex("3FFFD") << 236 | ((BigInteger.One << 236) - 1) / 3));
        Check("f256: narrowed to f128 it is f128's 1 / 3", SoftFloat.Convert(wideThird, f256, F128) == third);
        Check("f256: floor(-1/3) = -1, ceil(1/3) = 1, round(1/3) = 0", SoftFloat.RoundToInteger(SoftFloat.Neg(wideThird, f256), SoftFloat.Rounding.Floor, f256) == SoftFloat.FromInteger(-1, f256)
            && SoftFloat.RoundToInteger(wideThird, SoftFloat.Rounding.Ceiling, f256) == wideOne && SoftFloat.RoundToInteger(wideThird, SoftFloat.Rounding.Nearest, f256).IsZero);
        Check("f256: compare 1/3 < 1, -1 < 1/3", SoftFloat.Compare(wideThird, wideOne, f256) == -1 && SoftFloat.Compare(SoftFloat.FromInteger(-1, f256), wideThird, f256) == -1);
    }
}

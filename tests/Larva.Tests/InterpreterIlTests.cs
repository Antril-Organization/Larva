using System.Numerics;
using Larva.IL;
using Larva.IR;
using Larva.IR.Lowering;
using Larva.Runtime.Vm;

namespace Larva.Tests;

/// <summary>
/// The interpreter on IL written by hand: the operations the IR compiler does not emit (it lowers them otherwise) but
/// the format has and the VM runs. Float functions on doubles and on wide floats, three-way and branching comparisons,
/// stack shuffles, width conversions, and what a damaged function is stopped for.
/// </summary>
public sealed class InterpreterIlTests : CheckedTest
{
    private static readonly IrType[] Types = [IrType.F64, IrType.F128, IrType.F256, IrType.I64, IrType.Bool, IrType.I128, IrType.F32];
    private const int F64 = 0, F128 = 1, F256 = 2, I64 = 3, Bool = 4, I128 = 5, F32 = 6;

    /// <summary>The type token of what the functions of the test at hand return.</summary>
    private int result = I64;

    private static Operation Op(OpCode code, params long[] operands) => new(code, operands);
    private static Operation Op<T>(OpCode code, T sub, params long[] operands) where T : struct, Enum => new(code, sub, operands);

    /// <summary>
    /// Runs a function made of <paramref name="operations"/>: local 0 is its result (of type <see cref="result"/>), the
    /// next <paramref name="locals"/> are i64s, and each argument has the type of what is passed (a double is an f64).
    /// </summary>
    private object? Run(object[] arguments, int locals, params Operation[] operations)
    {
        var function = new IlFunction("f", arguments.Length, [result, .. Enumerable.Repeat(I64, locals)], new OperationBlock("f", operations))
        {
            ArgumentTypes = [.. arguments.Select(a => a is double ? F64 : I64)],
        };
        return new Interpreter(new IlModule(Types, [], [], [], [function])).Run("f", arguments);
    }

    private string Fails(object[] arguments, params Operation[] operations)
    {
        try
        {
            return "gave " + Run(arguments, 0, operations);
        }
        catch (VmException e)
        {
            return e.Message;
        }
        catch (IndexOutOfRangeException e)
        {
            return "IndexOutOfRangeException: " + e.Message; // not the interpreter's own error: a check says so
        }
    }

    private static readonly (FloatOp Op, Func<double, double> Host)[] Unary =
    [
        (FloatOp.Neg, x => -x), (FloatOp.Sqrt, Math.Sqrt), (FloatOp.Abs, Math.Abs), (FloatOp.Floor, Math.Floor), (FloatOp.Ceil, Math.Ceiling),
        (FloatOp.Round, x => Math.Round(x, MidpointRounding.ToEven)), (FloatOp.Trunc, Math.Truncate),
    ];

    private static readonly (FloatOp Op, Func<double, double, double> Host)[] Binary =
    [
        (FloatOp.Add, (x, y) => x + y), (FloatOp.Sub, (x, y) => x - y), (FloatOp.Mul, (x, y) => x * y), (FloatOp.Div, (x, y) => x / y), (FloatOp.Rem, (x, y) => x % y),
        (FloatOp.Min, Math.Min), (FloatOp.Max, Math.Max),
    ];

    // Values whose results are exact in every format (so a wide float's answer, back as a double, is the double's).
    private static readonly double[] Samples = [0.0, 2.25, -2.25, 0.5, -0.5, 1.5, 2.5, 3.5, -3.5, 7.0, 1e15, 0.25, 16.0, double.PositiveInfinity, double.NegativeInfinity];

    /// <summary>fp.sqrt, abs, floor, ceil, round (ties to even) and trunc, and fp.min / fp.max, on doubles: .NET's Math.</summary>
    [Fact]
    public void Float_functions_on_doubles_are_the_hosts()
    {
        result = F64;
        int wrong = 0;
        string first = "";
        foreach (var (op, host) in Unary)
        {
            foreach (double x in Samples.Append(double.NaN).Append(-0.0).Append(2.0))
            {
                var got = (double)Run([x], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Float, op), Op(OpCode.Return))!;
                if (!got.Equals(host(x)) && wrong++ == 0)
                    first = $"fp.{op}({x}) = {got}, the host {host(x)}";
            }
        }
        foreach (var (op, host) in Binary)
        {
            foreach (double x in Samples)
            {
                foreach (double y in Samples)
                {
                    var got = (double)Run([x, y], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.LoadArgument, 1), Op(OpCode.Float, op), Op(OpCode.Return))!;
                    if (!got.Equals(host(x, y)) && wrong++ == 0)
                        first = $"fp.{op}({x}, {y}) = {got}, the host {host(x, y)}";
                }
            }
        }
        Check("every function gives what Math gives", wrong == 0, $"{wrong} differ; {first}");
        Check("a float operation on integers takes them as numbers", Equals(Run([9L], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Float, FloatOp.Sqrt), Op(OpCode.Return)), 3.0));
    }

    /// <summary>The same functions on f128 and f256 (the VM's soft float), each answer converted back to f64: exact cases agree with the doubles'.</summary>
    [Fact]
    public void Float_functions_on_wide_floats_are_exact()
    {
        result = F64;
        foreach (int wide in new[] { F128, F256 })
        {
            int wrong = 0;
            string first = "";
            foreach (var (op, host) in Unary)
            {
                foreach (double x in Samples.Append(-0.0))
                {
                    var got = (double)Run([x], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.Conv, wide), Op(OpCode.Float, op), Op(OpCode.Convert, ConvertOp.Conv, F64), Op(OpCode.Return))!;
                    if (!got.Equals(host(x)) && wrong++ == 0)
                        first = $"fp.{op}({x}) = {got}, the double's {host(x)}";
                }
            }
            foreach (var (op, host) in Binary.Where(b => b.Op is FloatOp.Min or FloatOp.Max or FloatOp.Add or FloatOp.Sub))
            {
                foreach (double x in Samples.Where(double.IsFinite))
                {
                    foreach (double y in Samples.Where(s => double.IsFinite(s) && s != 1e15))
                    {
                        var got = (double)Run([x, y], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.Conv, wide), Op(OpCode.LoadArgument, 1), Op(OpCode.Convert, ConvertOp.Conv, wide),
                            Op(OpCode.Float, op), Op(OpCode.Convert, ConvertOp.Conv, F64), Op(OpCode.Return))!;
                        if (!got.Equals(host(x, y)) && wrong++ == 0)
                            first = $"fp.{op}({x}, {y}) = {got}, the double's {host(x, y)}";
                    }
                }
            }
            Check($"{Types[wide]}: every exact case gives the double's answer", wrong == 0, $"{wrong} differ; {first}");
            double Wide(FloatOp op, double x) => (double)Run([x], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.Conv, wide), Op(OpCode.Float, op), Op(OpCode.Convert, ConvertOp.Conv, F64), Op(OpCode.Return))!;
            Check($"{Types[wide]}: the root of a negative number, and of NaN, is NaN", double.IsNaN(Wide(FloatOp.Sqrt, -4.0)) && double.IsNaN(Wide(FloatOp.Sqrt, double.NaN)) && double.IsNaN(Wide(FloatOp.Floor, double.NaN)));
            Check($"{Types[wide]}: √2 is the double nearest to it", Math.Abs(Wide(FloatOp.Sqrt, 2.0) - Math.Sqrt(2.0)) <= 2.220446049250313E-16, Wide(FloatOp.Sqrt, 2.0).ToString("R"));
            Check($"{Types[wide]}: a rounding to zero keeps the sign", double.IsNegative(Wide(FloatOp.Ceil, -0.25)) && Wide(FloatOp.Ceil, -0.25) == 0 && double.IsNegative(Wide(FloatOp.Round, -0.5)) && !double.IsNegative(Wide(FloatOp.Floor, 0.25)));
            // min and max with a NaN are NaN.
            var nan = (double)Run([1.0, double.NaN], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.Conv, wide), Op(OpCode.LoadArgument, 1), Op(OpCode.Convert, ConvertOp.Conv, wide),
                Op(OpCode.Float, FloatOp.Min), Op(OpCode.Convert, ConvertOp.Conv, F64), Op(OpCode.Return))!;
            Check($"{Types[wide]}: the least of a number and NaN is NaN", double.IsNaN(nan));
        }
    }

    /// <summary>cmp.* pushes a bool (cmp.ord -1, 0 or 1) and br.* jumps when the condition holds: on integers and on floats, NaN unordered.</summary>
    [Fact]
    public void Comparisons_push_and_branch()
    {
        var conditions = new (Condition Condition, Func<int, bool> Holds)[]
        {
            (Condition.Eq, o => o == 0), (Condition.Ne, o => o != 0), (Condition.Lt, o => o < 0), (Condition.Le, o => o <= 0), (Condition.Gt, o => o > 0), (Condition.Ge, o => o >= 0),
        };
        int wrong = 0;
        string first = "";
        foreach (var (condition, holds) in conditions)
        {
            foreach (var (x, y) in new (object, object)[] { (1L, 2L), (2L, 1L), (-5L, -5L), (long.MinValue, long.MaxValue), (1.5, 2.5), (2.5, 1.5), (0.0, -0.0), (double.NegativeInfinity, 1.0) })
            {
                int order = x is long ? ((long)x).CompareTo((long)y) : (double)x == (double)y ? 0 : ((double)x).CompareTo((double)y);
                result = Bool;
                bool pushed = (bool)Run([x, y], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.LoadArgument, 1), Op(OpCode.Compare, condition), Op(OpCode.Return))!;
                // br.cc 5: taken → 1, not taken → 0.
                result = I64;
                long branched = (long)Run([x, y], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.LoadArgument, 1), Op(OpCode.Branch, condition, 5), Op(OpCode.Const, 0), Op(OpCode.Return), Op(OpCode.Const, 1), Op(OpCode.Return))!;
                if ((pushed != holds(order) || branched != (holds(order) ? 1 : 0)) && wrong++ == 0)
                    first = $"{x} {condition} {y}: pushed {pushed}, branched {branched}";
            }
            result = Bool;
            bool withNan = (bool)Run([double.NaN, 1.0], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.LoadArgument, 1), Op(OpCode.Compare, condition), Op(OpCode.Return))!;
            if (withNan != (condition == Condition.Ne) && wrong++ == 0)
                first = $"NaN {condition} 1 pushed {withNan}";
        }
        Check("every condition pushes and branches right", wrong == 0, $"{wrong} differ; {first}");
        result = I64;
        long Ord(object x, object y) => Convert.ToInt64(Run([x, y], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.LoadArgument, 1), Op(OpCode.Compare, Condition.Ord), Op(OpCode.Return)));
        Check("cmp.ord is -1, 0 or 1", Ord(1L, 2L) == -1 && Ord(2L, 2L) == 0 && Ord(3L, 2L) == 1 && Ord(-1.5, 2.0) == -1 && Ord(2.0, 2.0) == 0 && Ord(2.5, 2.0) == 1, $"{Ord(1L, 2L)} {Ord(2L, 2L)} {Ord(3L, 2L)}");
    }

    /// <summary>stk.pop, stk.swap and stk.mov (a local copied to another), the null literal and its test, and a safepoint that has nothing to do.</summary>
    [Fact]
    public void Stack_shuffles_and_literals()
    {
        Check("pop drops the top: 7", Equals(Run([7L, 8L], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.LoadArgument, 1), Op(OpCode.Stack, StackOp.Pop), Op(OpCode.Return)), 7L));
        Check("swap: 8 - 7 becomes 7 - 8", Equals(Run([8L, 7L], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.LoadArgument, 1), Op(OpCode.Stack, StackOp.Swap), Op(OpCode.Sub), Op(OpCode.Return)), -1L));
        Check("mov copies local 1 to local 2", Equals(Run([5L], 2, Op(OpCode.LoadArgument, 0), Op(OpCode.StoreLocal, 1), Op(OpCode.Stack, StackOp.Move, 2, 1), Op(OpCode.LoadLocal, 2), Op(OpCode.LoadLocal, 1), Op(OpCode.Add), Op(OpCode.Return)), 10L));
        Check("a safepoint in a program with no objects goes on", Equals(Run([4L], 0, Op(OpCode.System, SystemOp.Safepoint), Op(OpCode.LoadArgument, 0), Op(OpCode.System, SystemOp.Poll), Op(OpCode.Return)), 4L));
        result = Bool;
        Check("null is null", Equals(Run([], 0, Op(OpCode.Literal, LiteralOp.Null), Op(OpCode.Stack, StackOp.IsNull), Op(OpCode.Return)), true));
        Check("true and false", Equals(Run([], 0, Op(OpCode.Literal, LiteralOp.True), Op(OpCode.Return)), true) && Equals(Run([], 0, Op(OpCode.Literal, LiteralOp.False), Op(OpCode.Return)), false));
    }

    /// <summary>conv.sext, conv.zext and conv.trunc keep the low N bits (sext repeating the top one), on small integers and on wide ones.</summary>
    [Fact]
    public void Width_conversions_keep_the_low_bits()
    {
        long Small(ConvertOp op, long value, int width) => Convert.ToInt64(Run([value], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.Conv, I64), Op(OpCode.Convert, op, width), Op(OpCode.Return)));
        Check("sext 8 of 0x1FF is -1, of 0x17F is 127", Small(ConvertOp.SignExtend, 0x1FF, 8) == -1 && Small(ConvertOp.SignExtend, 0x17F, 8) == 127, Small(ConvertOp.SignExtend, 0x1FF, 8).ToString());
        Check("zext 8 of -1 is 255", Small(ConvertOp.ZeroExtend, -1, 8) == 255 && Small(ConvertOp.Truncate, 0x12345, 16) == 0x2345);
        Check("64 bits keep everything", Small(ConvertOp.SignExtend, long.MinValue + 5, 64) == long.MinValue + 5 && Small(ConvertOp.ZeroExtend, -9, 64) == -9);
        // An untyped integer (as the host passes it) and a wide one take the general path.
        Check("an untyped integer: sext 4 of 0xF is -1", Convert.ToInt64(Run([0xFL], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.SignExtend, 4), Op(OpCode.Return))) == -1
            && Convert.ToInt64(Run([0x1FL], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.ZeroExtend, 4), Op(OpCode.Return))) == 15);
        result = I128;
        var wide = Run([-2L], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.Conv, I128), Op(OpCode.Convert, ConvertOp.ZeroExtend, 100), Op(OpCode.Return));
        Check("an i128: zext 100 of -2 is 2^100 - 2", wide is BigInteger big && big == BigInteger.Pow(2, 100) - 2, wide?.ToString());
        wide = Run([-2L], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.Conv, I128), Op(OpCode.Convert, ConvertOp.SignExtend, 100), Op(OpCode.Return));
        Check("an i128: sext 100 of -2 is -2", wide is BigInteger same && same == -2, wide?.ToString());
        result = I64;
        Check("a bit cast of an f32 is its 32 bits", Convert.ToInt64(Run([1.5], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.Conv, F32), Op(OpCode.Convert, ConvertOp.BitCast, I64), Op(OpCode.Return))) == BitConverter.SingleToInt32Bits(1.5f),
            Run([1.5], 0, Op(OpCode.LoadArgument, 0), Op(OpCode.Convert, ConvertOp.Conv, F32), Op(OpCode.Convert, ConvertOp.BitCast, I64), Op(OpCode.Return))?.ToString());
    }

    /// <summary>A function that runs past its end, and operations the interpreter does not run, stop with an error that names them.</summary>
    [Fact]
    public void Damaged_functions_are_stopped()
    {
        string past = Fails([1L], Op(OpCode.LoadArgument, 0));
        Check("no return", past == "`f` ran past its last operation", past);
        foreach (var (name, op) in new (string, Operation)[]
        {
            ("conv.box", Op(OpCode.Convert, ConvertOp.Box, 0)), ("obj.typeof", Op(OpCode.Object, ObjectOp.TypeOf)), ("call.tail", Op(OpCode.CallExtended, CallOp.Tail, 0)),
            ("eh.finally", Op(OpCode.Exception, ExceptionOp.Finally)),
        })
        {
            string message;
            try { message = Fails([1L], Op(OpCode.LoadArgument, 0), op, Op(OpCode.Return)); }
            catch (Exception e) when (e is ArgumentException) { message = "not an operation: " + e.Message; }
            Check($"{name} is refused by name", message.Contains("is not supported by the interpreter"), message);
        }
        string rethrow = Fails([], Op(OpCode.Exception, ExceptionOp.Rethrow));
        Check("a rethrow with nothing caught", rethrow == "eh.rethrow outside an exception handler", rethrow);
        string data = Fails([], Op(OpCode.Literal, LiteralOp.Data, 3), Op(OpCode.Return));
        Check("a static array that does not exist", data == "lit.data 3: no such static array", data);
        string load = Fails([], Op(OpCode.Literal, LiteralOp.True), Op(OpCode.Stack, StackOp.LoadMem), Op(OpCode.Return));
        Check("a load through what is no pointer", load.StartsWith("cannot load through"), load);
    }

    /// <summary>Reading a global the module does not have is the interpreter's error (it has one for it), not an index out of range.</summary>
    [Fact]
    public void A_global_that_does_not_exist_is_an_error()
    {
        string global = Fails([], Op(OpCode.Literal, LiteralOp.Global, 3), Op(OpCode.Return));
        Check("a global that does not exist", global == "global 3 does not exist", global);
    }
}
